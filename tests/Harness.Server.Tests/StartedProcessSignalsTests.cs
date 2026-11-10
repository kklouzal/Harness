using System.Diagnostics;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class StartedProcessSignalsTests
{
    private static Process StartShell(string script)
    {
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardInput = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script);
        info.ArgumentList.Add("identity-" + Guid.NewGuid().ToString("N"));
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        Assert.True(process.Start());
        return process;
    }

    [Fact]
    public async Task SignalReachesTheStartedProcessThroughItsProvedHandleThenReportsItsExit()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Process handles are a Linux contract.");
        // The shell itself blocks in its read builtin: no child, and its command line stays
        // the started one.
        using var process = StartShell("read line");
        Assert.Equal(StartedProcessSignals.Outcome.Delivered, StartedProcessSignals.Signal(process, StartedProcessSignals.SigTerm));
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
        Assert.Equal(143, process.ExitCode);
        Assert.Equal(StartedProcessSignals.Outcome.Exited, StartedProcessSignals.Signal(process, StartedProcessSignals.SigKill));
    }

    // Process.Start returns once the child's exec has begun: for a moment the live child shows this runtime's command
    // line, then an empty one. A signal sent then must still reach it (about one immediate read in ten caught it so).
    [Fact]
    public async Task ASignalSentAsSoonAsStartReturnsReachesTheChildStillFinishingItsExec()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Process handles are a Linux contract.");
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var undelivered = 0;
            for (var attempt = 0; attempt < 50; attempt++)
            {
                using var process = StartShell("read line");
                if (StartedProcessSignals.Signal(process, StartedProcessSignals.SigKill) != StartedProcessSignals.Outcome.Delivered)
                {
                    undelivered++;
                    process.Kill();
                }
                await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken);
            }
            return undelivered;
        })));
        Assert.Equal(0, outcomes.Sum());
    }

    // A zombie's command line is empty, like a child still in exec, and a signal to it still succeeds: only its
    // terminated handle shows it has exited. It must be reported exited at once, not waited on as if starting.
    [Fact]
    public async Task AnExitedButUnreapedChildIsReportedExitedAtOnce()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Process handles are a Linux contract.");
        // The inner shell exits; its parent then becomes sleep, which never reaps it.
        using var parent = StartShell("/bin/sh -c true & exec /bin/sleep 30");
        try
        {
            var children = $"/proc/{parent.Id}/task/{parent.Id}/children";
            int zombie = 0;
            for (var attempt = 0; attempt < 200 && zombie == 0; attempt++)
            {
                if (File.ReadAllText(children).Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var only]
                    && File.ReadAllText($"/proc/{only}/stat").Split(") ")[1].StartsWith('Z'))
                    zombie = int.Parse(only);
                else await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.NotEqual(0, zombie);
            var started = new ProcessStartInfo("/bin/sh");
            started.ArgumentList.Add("-c");
            started.ArgumentList.Add("true");
            Assert.Equal(StartedProcessSignals.Outcome.Exited, StartedProcessSignals.Signal(zombie, started, StartedProcessSignals.SigKill));
        }
        finally
        {
            parent.Kill();
            await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    // Only a live child of this process can be mid-exec. Any other live process showing an empty line (a kernel thread
    // holding a reused PID) or this runtime's own line is another process: reported at once, never waited on.
    [Theory]
    [InlineData("empty", true, true, "Starting")]
    [InlineData("own", true, true, "Starting")]
    [InlineData("empty", true, false, "Other")]
    [InlineData("own", true, false, "Other")]
    [InlineData("empty", false, true, "Other")]
    [InlineData("other", true, true, "Other")]
    [InlineData("started", true, false, "Started")]
    public void OnlyALiveChildOfThisProcessIsWaitedOnWhileItsLineIsUndecided(string line, bool running, bool ours, string expected)
    {
        var started = new ProcessStartInfo("/bin/sh");
        started.ArgumentList.Add("-c");
        started.ArgumentList.Add("true");
        var (executable, arguments) = StartedProcessSignals.ExpectedCommandLine(started);
        byte[] actual = line switch
        {
            "empty" => [],
            "own" => File.ReadAllBytes("/proc/self/cmdline"),
            "other" => Encoding.UTF8.GetBytes("/bin/sleep\030\0"),
            _ => [.. executable, 0, .. arguments]
        };
        Assert.Equal(Enum.Parse<StartedProcessSignals.Identity>(expected), StartedProcessSignals.Identify(actual, started.FileName, executable, arguments,
            () => running, () => ours ? Environment.ProcessId : 2));
    }

    [Fact]
    public async Task APidThatNowNamesAnotherProcessIsReportedExitedAndNeverSignaled()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Process handles are a Linux contract.");
        // A live process stands in for the one a recycled PID names: the started argv expected
        // for that PID differs (another identity token), so nothing may be delivered to it.
        using var unrelated = StartShell("read line");
        try
        {
            var expected = new ProcessStartInfo("/bin/sh");
            expected.ArgumentList.Add("-c");
            expected.ArgumentList.Add("read line");
            expected.ArgumentList.Add("identity-" + Guid.NewGuid().ToString("N"));
            Assert.Equal(StartedProcessSignals.Outcome.Exited,
                StartedProcessSignals.Signal(unrelated.Id, expected, StartedProcessSignals.SigKill));
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            unrelated.Kill();
            await unrelated.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task IdentifiedGroupTerminationStopsTheGroupOnlyWhileItsLeaderIsRecognized()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/setsid"),
            "Process handles and setsid are Linux contracts.");
        var info = new ProcessStartInfo("/usr/bin/setsid") { UseShellExecute = false, RedirectStandardOutput = true };
        info.ArgumentList.Add("/bin/sh");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("sleep 60 & sleep 60 & echo ready; wait");
        info.ArgumentList.Add("group-" + Guid.NewGuid().ToString("N"));
        using var started = Process.Start(info)!;
        try
        {
            // The started process is not a group leader, so setsid execs the shell as the leader
            // of its own session and group: the group ID is the started PID.
            Assert.Equal("ready", await started.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken));
            var leader = started.Id;
            Assert.Equal(3, ExecTool.GetLiveProcessGroupMembers(leader).Count);

            // A leader PID that no longer names the identified process: nothing is signaled.
            Assert.True(await StartedProcessSignals.TerminateIdentifiedGroupAsync(leader, _ => false, TimeSpan.FromSeconds(1)));
            Assert.Equal(3, ExecTool.GetLiveProcessGroupMembers(leader).Count);

            Assert.True(await StartedProcessSignals.TerminateIdentifiedGroupAsync(leader, pid => pid == leader, TimeSpan.FromSeconds(2)));
            await started.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken);
            Assert.Empty(ExecTool.GetLiveProcessGroupMembers(leader));
        }
        finally
        {
            if (!started.HasExited) started.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void CommandLineMatchingIsExactExceptForThePathResolvedBareExecutableName()
    {
        static byte[] Line(params string[] argv) => Encoding.UTF8.GetBytes(string.Concat(argv.Select(value => value + "\0")));
        var absolute = new ProcessStartInfo("/app/harness-exec-launcher");
        absolute.ArgumentList.Add("--identity");
        absolute.ArgumentList.Add("0123");
        var (executable, arguments) = StartedProcessSignals.ExpectedCommandLine(absolute);
        Assert.True(StartedProcessSignals.Matches(Line("/app/harness-exec-launcher", "--identity", "0123"),
            absolute.FileName, executable, arguments));
        Assert.False(StartedProcessSignals.Matches(Line("/app/harness-exec-launcher", "--identity", "0124"),
            absolute.FileName, executable, arguments));
        Assert.False(StartedProcessSignals.Matches(Line("/other/harness-exec-launcher", "--identity", "0123"),
            absolute.FileName, executable, arguments));
        Assert.False(StartedProcessSignals.Matches(Line("/app/harness-exec-launcher", "--identity", "0123", "extra"),
            absolute.FileName, executable, arguments));
        Assert.False(StartedProcessSignals.Matches([], absolute.FileName, executable, arguments)); // zombie

        var bare = new ProcessStartInfo("python3");
        bare.ArgumentList.Add("helper.py");
        (executable, arguments) = StartedProcessSignals.ExpectedCommandLine(bare);
        Assert.True(StartedProcessSignals.Matches(Line("/usr/bin/python3", "helper.py"), bare.FileName, executable, arguments));
        Assert.True(StartedProcessSignals.Matches(Line("python3", "helper.py"), bare.FileName, executable, arguments));
        Assert.False(StartedProcessSignals.Matches(Line("/usr/bin/notpython3", "helper.py"), bare.FileName, executable, arguments));
        Assert.Throws<InvalidOperationException>(() => StartedProcessSignals.ExpectedCommandLine(new ProcessStartInfo("bin/tool")));
        Assert.Throws<InvalidOperationException>(() => StartedProcessSignals.ExpectedCommandLine(new ProcessStartInfo("/bin/tool", "a b")));
    }
}

public sealed class LanguageProcessStopTests
{
    [Fact]
    public async Task AnUnconfirmedStopIsReturnedForTheOwningOutcomeNotSwallowed()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Process handles are a Linux contract.");
        // A start whose argv is a single Arguments string cannot be proved by its command line,
        // so supervised termination refuses it: the stop is unconfirmed and nothing is signaled.
        using var process = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
        try
        {
            var cleanup = await LanguageProcess.StopAsync(process, useTrustedLauncher: true);
            Assert.NotNull(cleanup);
            Assert.Contains("could not be confirmed stopped", cleanup);
            Assert.False(process.HasExited);
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        Assert.Null(await LanguageProcess.StopAsync(process, useTrustedLauncher: true)); // exited: nothing to stop
    }

    [Fact]
    public void CleanupFailureKeepsThePrimaryFailureAndCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var cancelled = Assert.IsType<OperationCanceledException>(
            LanguageProcess.WithCleanupFailure(new OperationCanceledException("cancelled", source.Token), "stuck"), exactMatch: false);
        Assert.Equal(source.Token, cancelled.CancellationToken);
        var cause = Assert.IsType<AggregateException>(cancelled.InnerException);
        Assert.Equal(2, cause.InnerExceptions.Count);
        var primary = new InvalidDataException("broken output");
        var failed = Assert.IsType<IOException>(LanguageProcess.WithCleanupFailure(primary, "stuck"));
        Assert.Contains("broken output", failed.Message);
        Assert.Contains("stuck", failed.Message);
        Assert.Same(primary, Assert.IsType<AggregateException>(failed.InnerException).InnerExceptions[0]);
    }
}
