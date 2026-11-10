using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The managed sandbox is a .NET runtime that execs its target, so it never shuts down: any debugger pipe or diagnostic
/// socket it opened in TMPDIR at startup was left behind for every launch (thousands per SubagentStoreTests run filled
/// the /tmp inode table; the server's upstream git leaked them into its pod's /tmp). It starts without them, and its
/// target does not see the setting.
/// </summary>
public sealed class ExecSandboxDiagnosticsTests
{
    [Theory]
    [InlineData(false)]
    // As git and exec do: the caller replaces the whole environment after the start is built.
    [InlineData(true)]
    public async Task AManagedSandboxLaunchLeavesNothingInTmpdirAndItsTargetDoesNotSeeTheSetting(bool replaceEnvironment)
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "The managed sandbox is Linux Landlock confinement.");
        var workspace = Directory.CreateTempSubdirectory("harness-sandbox-diagnostics-workspace-");
        // A TMPDIR of its own, so every file the launch creates there is counted and no other process's is.
        var tmp = Directory.CreateTempSubdirectory("harness-sandbox-diagnostics-tmp-");
        try
        {
            var start = ExecSandbox.BuildStartInfo(workspace.FullName, $"printenv {ExecSandbox.DiagnosticsVariable}; printf done");
            if (replaceEnvironment)
            {
                start.Environment.Clear();
                start.Environment["PATH"] = ExecTool.SystemPath;
            }
            start.Environment["TMPDIR"] = tmp.FullName;
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0, await error);
            // printenv printed nothing before "done": the target's environment does not carry the setting.
            Assert.Equal("done", await output);
            Assert.Empty(tmp.EnumerateFileSystemInfos());
        }
        finally
        {
            workspace.Delete(recursive: true);
            tmp.Delete(recursive: true);
        }
    }
}
