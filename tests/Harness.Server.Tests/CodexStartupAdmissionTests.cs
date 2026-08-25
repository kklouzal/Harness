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
        var settings = new CodexSettings("/usr/local/bin/codex", _home, "codex-cli 0.149.0");
        var probe = new StubProbe(new(0, "codex-cli 0.149.0\n", string.Empty));
        var admission = new CodexStartupAdmission(settings, probe, Configuration(_home));

        await admission.AdmitAsync();

        Assert.Equal("/usr/local/bin/codex", probe.ExecutablePath);
    }

    [Theory]
    [InlineData("codex-cli 0.148.0")]
    [InlineData("codex-cli 0.149.0 extra")]
    [InlineData("")]
    public async Task RejectsAnyNonExactExecutableVersion(string version)
    {
        var settings = new CodexSettings("/usr/local/bin/codex", _home, "codex-cli 0.149.0");
        var admission = new CodexStartupAdmission(
            settings, new StubProbe(new(0, version, string.Empty)), Configuration(_home));

        var error = await Assert.ThrowsAsync<CodexStartupAdmissionException>(() => admission.AdmitAsync());

        Assert.Contains("exact version", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsEffectiveHomeThatDoesNotExactlyMatchConfiguredHome()
    {
        var settings = new CodexSettings("/usr/local/bin/codex", _home, "codex-cli 0.149.0");
        var admission = new CodexStartupAdmission(
            settings, new StubProbe(new(0, "codex-cli 0.149.0", string.Empty)),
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
        var probe = new StubProbe(new(0, "codex-cli 0.149.0", string.Empty));
        var admission = new CodexStartupAdmission(
            new CodexSettings("/usr/local/bin/codex", _home, "codex-cli 0.149.0"),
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
        await File.WriteAllTextAsync(executable, "#!/bin/sh\nprintf 'codex-cli 0.149.0\\n'\nprintf 'bounded stderr' >&2\n");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(executable,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = await new CodexVersionProbe().ProbeAsync(executable, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("codex-cli 0.149.0\n", result.StandardOutput);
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
        var settings = new CodexSettings("/opt/codex", _home, "codex-cli 0.149.0");

        var options = settings.LaunchOptions("/work");

        Assert.Equal("/opt/codex", options.FileName);
        Assert.Equal(["app-server", "--stdio"], options.Arguments);
        Assert.Equal(_home, options.Environment!["CODEX_HOME"]);
        Assert.Equal("/work", options.WorkingDirectory);
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private static IConfiguration Configuration(string home) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["CODEX_HOME"] = home }).Build();

    private sealed class StubProbe(CodexVersionProbeResult result) : ICodexVersionProbe
    {
        internal string? ExecutablePath { get; private set; }

        public Task<CodexVersionProbeResult> ProbeAsync(
            string executablePath,
            CancellationToken cancellationToken)
        {
            ExecutablePath = executablePath;
            return Task.FromResult(result);
        }
    }
}
