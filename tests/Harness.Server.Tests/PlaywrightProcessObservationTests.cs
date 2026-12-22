using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Harness.Storage;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PlaywrightProcessObservationTests : IClassFixture<PlaywrightObservationNativeFixture>
{
    private const string Node = "/usr/local/bin/node";
    private const string Script = "/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js";
    private readonly PlaywrightObservationNativeFixture native;
    public PlaywrightProcessObservationTests(PlaywrightObservationNativeFixture native) => this.native = native;

    [Theory]
    [InlineData("")]
    [InlineData("--headed")]
    [InlineData("--idle-timeout=0")]
    [InlineData("--browser=chromium")]
    [InlineData("--endpoint=http://127.0.0.1:9222")]
    public void ExactPinnedDaemonArgumentsAreDiscoveryOnly(string option)
    {
        var command = $"{Node}\0{Script}\0owned-session\0" + (option.Length == 0 ? "" : option + "\0");
        Assert.True(PlaywrightProcessObservationReader.TryDaemonCommandLine(command, out var session, out var malformed));
        Assert.False(malformed);
        Assert.Equal("owned-session", session);
    }

    [Theory]
    [InlineData("/usr/bin/node\0other.js\0session\0", false)]
    [InlineData("/usr/local/bin/node\0/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js\0session", true)]
    [InlineData("/usr/local/bin/node\0/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js\0\0", true)]
    [InlineData("/usr/local/bin/node\0/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js\0session\0--unknown\0", true)]
    public void WrongOrMalformedArgumentVectorsNeverBecomeDaemons(string command, bool expectedMalformed)
    {
        Assert.False(PlaywrightProcessObservationReader.TryDaemonCommandLine(command, out var session, out var malformed));
        Assert.Null(session);
        Assert.Equal(expectedMalformed, malformed);
    }

    [Fact]
    public void PinnedDirectoryRetainsOldIdentityWhenItsNumericPathIsReplaced()
    {
        using var fixture = new ProcFixture();
        fixture.Write(41, "(old name) with ) parentheses", 12, 123456789012345UL);
        using var pinned = fixture.Pin(41);
        Directory.Move(fixture.PathFor(41), fixture.PathFor(41) + "-retired");
        fixture.Write(41, "new", 13, 987UL);

        var old = PlaywrightProcessObservationReader.ObservePinned(pinned, 41, fixture.Workspaces);
        using var replacement = fixture.Pin(41);
        var current = PlaywrightProcessObservationReader.ObservePinned(replacement, 41, fixture.Workspaces);

        Assert.Equal(PlaywrightProcessObservationKind.Daemon, old.Kind);
        Assert.Equal(12, old.ParentProcessId);
        Assert.Equal(123456789012345UL, old.StartTicks);
        Assert.Equal(13, current.ParentProcessId);
        Assert.Equal(987UL, current.StartTicks);
        Assert.Equal(fixture.Workspace, old.Workspace);
        Assert.Equal(fixture.Workspace, old.ActualWorkingDirectory);
        // This is an actual openat directory-slot oracle, not an actual kernel
        // PID-wrap experiment and not proof either process belongs to Harness.
    }

    [Fact]
    public void NestedCwdPreservesTheSdkNamespaceCandidateSeparatelyFromItsAgentWorkspace()
    {
        using var fixture = new ProcFixture();
        fixture.Write(41, "daemon", 12, 10);
        var nested = Path.Combine(fixture.Workspace, "nested", "manual");
        Directory.CreateDirectory(nested);
        File.Delete(Path.Combine(fixture.PathFor(41), "cwd"));
        File.CreateSymbolicLink(Path.Combine(fixture.PathFor(41), "cwd"), nested);
        using var pinned = fixture.Pin(41);

        var observed = PlaywrightProcessObservationReader.ObservePinned(pinned, 41, fixture.Workspaces);

        Assert.Equal(PlaywrightProcessObservationKind.Daemon, observed.Kind);
        Assert.Equal(fixture.Workspace, observed.Workspace);
        Assert.Equal(nested, observed.ActualWorkingDirectory);
        // A nested .playwright marker can identify a distinct SDK namespace;
        // the metadata reader does not replace it with the agent's root cwd.
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("41 (name) S 1 2")]
    [InlineData("wrong_pid")]
    public void MalformedStatIsUnknownInsteadOfAbsence(string value)
    {
        using var fixture = new ProcFixture();
        fixture.Write(41, "name", 12, 10);
        File.WriteAllText(Path.Combine(fixture.PathFor(41), "stat"), value == "wrong_pid" ? ProcFixture.Stat(42, "name", 12, 10) : value);
        using var pinned = fixture.Pin(41);
        Assert.Equal(PlaywrightProcessObservationKind.Unknown,
            PlaywrightProcessObservationReader.ObservePinned(pinned, 41, fixture.Workspaces).Kind);
    }

    [Theory]
    [InlineData("cmdline")]
    [InlineData("stat")]
    public void OversizedMetadataFailsWithAnExplicitUnknown(string file)
    {
        using var fixture = new ProcFixture();
        fixture.Write(41, "name", 12, 10);
        var maximum = file == "cmdline" ? PlaywrightProcessObservationReader.MaximumCommandLineBytes
            : PlaywrightProcessObservationReader.MaximumStatBytes;
        var content = new byte[maximum + 1];
        if (file == "cmdline") Encoding.UTF8.GetBytes($"{Node}\0{Script}\0").CopyTo(content, 0);
        File.WriteAllBytes(Path.Combine(fixture.PathFor(41), file), content);
        using var pinned = fixture.Pin(41);
        Assert.Equal(PlaywrightProcessObservationKind.Unknown,
            PlaywrightProcessObservationReader.ObservePinned(pinned, 41, fixture.Workspaces).Kind);
    }

    [Fact]
    public void InvalidUtf8AndMissingCwdDoNotMasqueradeAsGone()
    {
        using var fixture = new ProcFixture();
        fixture.Write(41, "name", 12, 10);
        using var pinned = fixture.Pin(41);
        File.Delete(Path.Combine(fixture.PathFor(41), "cwd"));
        Assert.Equal(PlaywrightProcessObservationKind.Unknown,
            PlaywrightProcessObservationReader.ObservePinned(pinned, 41, fixture.Workspaces).Kind);
        File.WriteAllBytes(Path.Combine(fixture.PathFor(41), "cmdline"), [.. Encoding.UTF8.GetBytes($"{Node}\0{Script}\0"), 0xff, 0]);
        var invalid = PlaywrightProcessObservationReader.ObservePinned(pinned, 41, fixture.Workspaces);
        Assert.Equal(PlaywrightProcessObservationKind.Unknown, invalid.Kind);
        Assert.Equal("invalid_metadata_utf8", invalid.Error);
    }

    // An agent's own commands share the Pod: `find | xargs grep` passes 128 KiB of arguments, a file
    // name can be Latin-1, and a program can overwrite its title. None of them may stop the browser.
    [Theory]
    [InlineData("oversized")]
    [InlineData("not_utf8")]
    [InlineData("no_final_nul")]
    [InlineData("empty")]
    public void AnotherProgramsCommandLineLeavesTheScanComplete(string kind)
    {
        using var fixture = new ProcFixture();
        Directory.CreateDirectory(fixture.PathFor(41));
        File.WriteAllBytes(Path.Combine(fixture.PathFor(41), "cmdline"), kind switch
        {
            "oversized" => [.. "/usr/bin/grep\0"u8, .. Enumerable.Repeat((byte)'a', PlaywrightProcessObservationReader.MaximumCommandLineBytes), 0],
            "not_utf8" => [.. "cat\0caf"u8, 0xe9, 0],
            "no_final_nul" => [.. "worker: idle"u8],
            _ => []
        });
        fixture.Write(42, "daemon", 12, 10);
        using var root = fixture.PinRoot();

        var scan = PlaywrightProcessObservationReader.ScanPinnedRoot(root, [41, 42], fixture.Workspaces);

        Assert.True(scan.Complete, scan.Error);
        Assert.Equal([PlaywrightProcessObservationKind.Unmatched, PlaywrightProcessObservationKind.Daemon],
            scan.Observations.Select(item => item.Kind));
    }

    [Theory]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void ScanDistinguishesExactBoundEofFromAnotherUnobservedProcess(int count, bool complete)
    {
        using var fixture = new ProcFixture();
        Directory.CreateDirectory(fixture.PathFor(41));
        File.WriteAllText(Path.Combine(fixture.PathFor(41), "cmdline"), "other-process\0");
        using var root = fixture.PinRoot();
        var scan = PlaywrightProcessObservationReader.ScanPinnedRoot(root, Enumerable.Repeat(41, count), fixture.Workspaces);
        Assert.Equal(complete, scan.Complete);
        Assert.Equal(Math.Min(count, 4096), scan.Observations.Count);
        Assert.Equal(complete ? null : "process_scan_bound", scan.Error);
    }

    [Fact]
    public void ScanRetainsAnExplicitUnknownOnEnumerationFailure()
    {
        using var fixture = new ProcFixture();
        using var root = fixture.PinRoot();
        static IEnumerable<int> FailedEnumeration()
        {
            yield return 41;
            throw new UnauthorizedAccessException("Private fixture path must not be echoed.");
        }
        var scan = PlaywrightProcessObservationReader.ScanPinnedRoot(root, FailedEnumeration(), fixture.Workspaces);
        Assert.False(scan.Complete);
        Assert.Single(scan.Observations);
        Assert.Equal("process_observation_failed", scan.Error);
    }

    [Fact]
    public async Task ActualNondumpableCandidateIsUnknownAndPinnedExitedTaskIsGone()
    {
        using var fixture = new ProcFixture();
        await using (var denied = await native.StartAsync(fixture.Workspace, denyInspection: true))
        {
            var observation = PlaywrightProcessObservationReader.Observe(denied.Process.Id, fixture.Workspaces);
            Assert.Equal(PlaywrightProcessObservationKind.Unknown, observation.Kind);
            Assert.Contains("errno_", observation.Error, StringComparison.Ordinal);
        }
        await using var child = await native.StartAsync(fixture.Workspace, denyInspection: false);
        var alive = PlaywrightProcessObservationReader.Observe(child.Process.Id, fixture.Workspaces);
        Assert.Equal(PlaywrightProcessObservationKind.Daemon, alive.Kind);
        Assert.Equal(Environment.ProcessId, alive.ParentProcessId);
        Assert.NotNull(alive.StartTicks);
        Assert.Equal(fixture.Workspace, alive.ActualWorkingDirectory);
        using var pinned = ProcFixture.PinDirectory($"/proc/{child.Process.Id}");
        await child.StopAsync();
        var exited = PlaywrightProcessObservationReader.ObservePinned(pinned, child.Process.Id, fixture.Workspaces);
        Assert.Equal(PlaywrightProcessObservationKind.Gone, exited.Kind);
        // Forged argv intentionally qualifies as discovery metadata. Only the
        // separate native owner's adopted-child protocol can establish ownership.
    }

    private sealed class ProcFixture : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("harness-proc-observation-").FullName;
        internal string Workspaces => Path.Combine(directory, "workspaces");
        internal string Workspace { get; }
        internal ProcFixture() { Workspace = Path.Combine(Workspaces, Guid.NewGuid().ToString("D")); Directory.CreateDirectory(Workspace); }
        internal string PathFor(int id) => Path.Combine(directory, id.ToString(CultureInfo.InvariantCulture));
        internal SafeFileHandle Pin(int id) => PinDirectory(PathFor(id));
        internal SafeFileHandle PinRoot() => PinDirectory(directory);
        internal void Write(int id, string name, int parent, ulong start)
        {
            Directory.CreateDirectory(PathFor(id));
            File.WriteAllText(Path.Combine(PathFor(id), "cmdline"), $"{Node}\0{Script}\0fixture-session\0");
            File.WriteAllText(Path.Combine(PathFor(id), "stat"), Stat(id, name, parent, start));
            File.CreateSymbolicLink(Path.Combine(PathFor(id), "cwd"), Workspace);
        }
        internal static string Stat(int id, string name, int parent, ulong start) =>
            $"{id} ({name}) S {parent} " + string.Join(' ', Enumerable.Repeat("0", 17)) + $" {start}\n";
        internal static SafeFileHandle PinDirectory(string path)
        {
            var descriptor = Open(path, LinuxOpenFlags.Directory | LinuxOpenFlags.CloseOnExec);
            Assert.True(descriptor >= 0, $"Fixture directory open failed with errno {Marshal.GetLastPInvokeError()}.");
            return new((IntPtr)descriptor, ownsHandle: true);
        }
        public void Dispose() => Directory.Delete(directory, recursive: true);
        [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern int Open(string path, int flags);
    }
}

// Existing Linux/GCC test prerequisites; this exact helper owns no descendants.
// Re-exec gives genuine kernel argv/cwd metadata without installing vendor files.
public sealed class PlaywrightObservationNativeFixture : IAsyncLifetime
{
    private readonly string directory = Directory.CreateTempSubdirectory("harness-proc-native-").FullName;
    private string Executable => Path.Combine(directory, "observation-fixture");
    public async ValueTask InitializeAsync()
    {
        var source = Path.Combine(directory, "fixture.c");
        await File.WriteAllTextAsync(source, """
            #include <sys/prctl.h>
            #include <stdio.h>
            #include <string.h>
            #include <unistd.h>
            int main(int argc,char **argv) {
                if(argc==2) {
                    execl("/proc/self/exe","/usr/local/bin/node",
                        "/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js",
                        "fixture-session",strcmp(argv[1],"denied")==0?"--profile=denied":"--headed",(char*)0);
                    return 2;
                }
                alarm(20);
                if(argc!=4) return 3;
                if(strcmp(argv[3],"--profile=denied")==0 && prctl(PR_SET_DUMPABLE,0,0,0,0)!=0) return 4;
                puts("ready"); fflush(stdout);
                char value; return read(STDIN_FILENO,&value,1)<0?5:0;
            }
            """, TestContext.Current.CancellationToken);
        var start = new ProcessStartInfo("timeout") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "30s", "gcc", "-O2", "-Wall", "-Wextra", "-Werror", "-o", Executable, source }) start.ArgumentList.Add(arg);
        using var compiler = Process.Start(start) ?? throw new InvalidOperationException("Fixture compiler could not start.");
        var output = compiler.StandardOutput.ReadToEndAsync();
        var error = compiler.StandardError.ReadToEndAsync();
        await compiler.WaitForExitAsync();
        await Task.WhenAll(output, error);
        Assert.True(compiler.ExitCode == 0, $"Observation fixture compilation failed: {await output}\n{await error}");
    }
    internal async Task<NativeChild> StartAsync(string workspace, bool denyInspection)
    {
        var start = new ProcessStartInfo(Executable)
        { WorkingDirectory = workspace, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(denyInspection ? "denied" : "readable");
        var child = new NativeChild(Process.Start(start) ?? throw new InvalidOperationException("Native observation fixture could not start."));
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            Assert.Equal("ready", await child.Process.StandardOutput.ReadLineAsync(deadline.Token));
            return child;
        }
        catch { await child.DisposeAsync(); throw; }
    }
    public ValueTask DisposeAsync() { Directory.Delete(directory, recursive: true); return ValueTask.CompletedTask; }
    internal sealed class NativeChild(Process process) : IAsyncDisposable
    {
        internal Process Process { get; } = process;
        internal async Task StopAsync()
        {
            Process.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await Process.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, Process.ExitCode);
        }
        public async ValueTask DisposeAsync() { try { await StopAsync(); } finally { Process.Dispose(); } }
    }
}
