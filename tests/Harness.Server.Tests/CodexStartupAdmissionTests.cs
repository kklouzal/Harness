using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexStartupAdmissionTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"harness-codex-{Guid.NewGuid():N}");

    public CodexStartupAdmissionTests()
    {
        Directory.CreateDirectory(_home);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(_home,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task AcceptsExactVersionAndExactEffectiveHomeWithoutRequiringLogin()
    {
        var settings = new CodexSettings("/usr/local/bin/codex", _home, CodexSettings.DefaultRequiredVersion);
        var probe = new StubProbe(new(0, CodexSettings.DefaultRequiredVersion + "\n", string.Empty));
        var admission = new CodexStartupAdmission(settings, probe, Configuration(_home));

        await admission.AdmitAsync();

        Assert.Equal("/usr/local/bin/codex-code-mode-host", probe.ExecutablePath);
    }

    [Fact]
    public async Task MissingCodeModeHostFailsAdmissionAfterValidMainExecutable()
    {
        var executable = Path.Combine(_home, "codex");
        await WriteExecutableAsync(executable, $"#!/bin/sh\nprintf '{CodexSettings.DefaultRequiredVersion}\\n'\n");
        var admission = new CodexStartupAdmission(
            new CodexSettings(executable, _home, CodexSettings.DefaultRequiredVersion),
            new CodexVersionProbe(), Configuration(_home));

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => admission.AdmitAsync());

        Assert.Contains("code-mode host", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbesHostBesideResolvedMainExecutable()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_home, "bin"));
        var executable = Path.Combine(directory.FullName, "codex");
        await WriteExecutableAsync(executable, "#!/bin/sh\nexit 0\n");
        var link = Path.Combine(_home, "codex-link");
        File.CreateSymbolicLink(link, executable);
        var probe = new StubProbe(new(0, CodexSettings.DefaultRequiredVersion, string.Empty));
        var admission = new CodexStartupAdmission(
            new CodexSettings(link, _home, CodexSettings.DefaultRequiredVersion), probe, Configuration(_home));

        await admission.AdmitAsync();

        Assert.Equal(Path.Combine(directory.FullName, "codex-code-mode-host"), probe.ExecutablePath);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(0, "unexpected executable")]
    public async Task RejectsUnusableCodeModeHost(int exitCode, string output)
    {
        var admission = new CodexStartupAdmission(
            new CodexSettings("/usr/local/bin/codex", _home, CodexSettings.DefaultRequiredVersion),
            new StubProbe(new(0, CodexSettings.DefaultRequiredVersion, string.Empty), new(exitCode, output, string.Empty)),
            Configuration(_home));

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => admission.AdmitAsync());

        Assert.Contains("code-mode host", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("codex-cli 0.148.0")]
    [InlineData("codex-cli 0.149.0")]
    [InlineData(CodexSettings.DefaultRequiredVersion + " extra")]
    [InlineData("")]
    public async Task RejectsAnyNonExactExecutableVersion(string version)
    {
        var settings = new CodexSettings("/usr/local/bin/codex", _home, CodexSettings.DefaultRequiredVersion);
        var admission = new CodexStartupAdmission(
            settings, new StubProbe(new(0, version, string.Empty)), Configuration(_home));

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => admission.AdmitAsync());

        Assert.Contains("exact version", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsEffectiveHomeThatDoesNotExactlyMatchConfiguredHome()
    {
        var settings = new CodexSettings("/usr/local/bin/codex", _home, CodexSettings.DefaultRequiredVersion);
        var admission = new CodexStartupAdmission(
            settings, new StubProbe(new(0, CodexSettings.DefaultRequiredVersion, string.Empty)),
            Configuration(_home + "-other"));

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => admission.AdmitAsync());

        Assert.Contains("CODEX_HOME", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsNonPrivateConfiguredHomeBeforeLaunchingCodex()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.SetUnixFileMode(_home,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead);
        var probe = new StubProbe(new(0, CodexSettings.DefaultRequiredVersion, string.Empty));
        var admission = new CodexStartupAdmission(
            new CodexSettings("/usr/local/bin/codex", _home, CodexSettings.DefaultRequiredVersion),
            probe,
            Configuration(_home));

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => admission.AdmitAsync());

        Assert.Contains("mode 0700", error.Message, StringComparison.Ordinal);
        Assert.Null(probe.ExecutablePath);
    }

    [Fact]
    public async Task VersionProbeCapturesExactDirectProcessOutput()
    {
        var executable = Path.Combine(_home, "codex-version-probe");
        await File.WriteAllTextAsync(executable, $"#!/bin/sh\nprintf '{CodexSettings.DefaultRequiredVersion}\\n'\nprintf 'bounded stderr' >&2\n");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(executable,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = await new CodexVersionProbe().ProbeAsync(executable, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(CodexSettings.DefaultRequiredVersion + "\n", result.StandardOutput);
        Assert.Equal("bounded stderr", result.StandardError);
    }

    [Fact]
    public async Task VersionProbeRejectsOversizedMultibyteOutput()
    {
        var executable = Path.Combine(_home, "codex-version-probe-oversized");
        await File.WriteAllTextAsync(executable,
            "#!/bin/sh\nprintf '\\303\\251%.0s' $(seq 1 4096)\n");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(executable,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() =>
            new CodexVersionProbe().ProbeAsync(executable, CancellationToken.None));

        Assert.Contains("exceeded", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LaunchOptionsForceExactConfiguredHomeAndExecutable()
    {
        var settings = new CodexSettings("/opt/codex", _home, CodexSettings.DefaultRequiredVersion);

        var options = settings.LaunchOptions("/work");

        Assert.Equal("/opt/codex", options.FileName);
        Assert.Equal(["app-server", "--stdio"], options.Arguments);
        Assert.Equal(_home, options.Environment!["CODEX_HOME"]);
        Assert.Equal("/work", options.WorkingDirectory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionProbeStopsAndJoinsProcessWhenEitherOutputPipeExceedsLimit(bool stderr)
    {
        var executable = Path.Combine(_home, "codex-version-probe-continuous");
        await WriteExecutableAsync(executable,
            "#!/bin/sh\nprintf '%s' \"$$\" > \"$0.pid\"\n"
            + "while :; do printf '012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789'; done"
            + (stderr ? " >&2\n" : "\n"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() =>
                new CodexVersionProbe().ProbeAsync(executable, deadline.Token));

            Assert.Contains("exceeded", error.Message, StringComparison.Ordinal);
            AssertProcessExited(executable);
        }
        finally { StopProbeIfRunning(executable); }
    }

    [Fact]
    public async Task VersionProbeDeadlineStopsAndJoinsProcess()
    {
        var executable = Path.Combine(_home, "codex-version-probe-timeout");
        await WriteExecutableAsync(executable,
            "#!/bin/sh\nprintf '%s' \"$$\" > \"$0.pid\"\nexec /bin/sleep 60\n");
        using var safetyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() =>
                new CodexVersionProbe().ProbeAsync(executable, safetyDeadline.Token));

            Assert.Contains("10-second timeout", error.Message, StringComparison.Ordinal);
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            Assert.False(safetyDeadline.IsCancellationRequested);
            AssertProcessExited(executable);
        }
        finally { StopProbeIfRunning(executable); }
    }

    [Fact]
    public async Task VersionProbeCallerCancellationStopsAndJoinsProcess()
    {
        var executable = Path.Combine(_home, "codex-version-probe-cancel");
        await WriteExecutableAsync(executable,
            "#!/bin/sh\nprintf '%s' \"$$\" > \"$0.pid\"\nwhile :; do :; done\n");
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var probe = new CodexVersionProbe().ProbeAsync(executable, cancellation.Token);
        try
        {
            while (!File.Exists(executable + ".pid"))
                await Task.Delay(10, deadline.Token);
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
            AssertProcessExited(executable);
        }
        finally
        {
            await cancellation.CancelAsync();
            StopProbeIfRunning(executable);
            try { await probe; }
            catch { /* The expected failure has already been asserted; join before fixture cleanup. */ }
        }
    }

    private static async Task WriteExecutableAsync(string path, string contents)
    {
        await File.WriteAllTextAsync(path, contents);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void AssertProcessExited(string executable)
    {
        var pid = int.Parse(File.ReadAllText(executable + ".pid"));
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process) Assert.True(process.HasExited, "Version probe left its process running.");
    }

    private static void StopProbeIfRunning(string executable)
    {
        if (!File.Exists(executable + ".pid")) return;
        var pid = int.Parse(File.ReadAllText(executable + ".pid"));
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private static IConfiguration Configuration(string home) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["CODEX_HOME"] = home }).Build();

    private sealed class StubProbe(CodexVersionProbeResult result, CodexVersionProbeResult? hostResult = null) : ICodexVersionProbe
    {
        internal string? ExecutablePath { get; private set; }

        public Task<CodexVersionProbeResult> ProbeAsync(
            string executablePath,
            CancellationToken cancellationToken, string argument = "--version")
        {
            ExecutablePath = executablePath;
            return Task.FromResult(argument == "--help"
                ? hostResult ?? new(0, "Usage: codex-code-mode-host [OPTIONS]", string.Empty)
                : result);
        }
    }
}
