using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecProcessGroupObservationTests : IDisposable
{
    private readonly string _procRoot = Directory.CreateTempSubdirectory("harness-proc-observation-").FullName;

    [Fact]
    public async Task RetiredProcDescriptorDoesNotHideRemainingGroupMembers()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("This observation contract requires Linux procfs.");
        using var child = new Process
        {
            StartInfo = new ProcessStartInfo("/bin/bash")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "--noprofile", "--norc", "-c", "read -r line" }
            }
        };
        Assert.True(child.Start());
        Exception? failure = null;
        try
        {
            // Opening before exit pins the old proc inode. Reaping before the
            // read makes ESRCH deterministic, without sleeps or injected errors.
            using var descriptor = File.OpenRead($"/proc/{child.Id}/stat");
            child.Kill();
            await child.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
            var retired = Path.Combine(Directory.CreateDirectory(Path.Combine(_procRoot, child.Id.ToString())).FullName, "stat");
            File.CreateSymbolicLink(retired, $"/proc/self/fd/{descriptor.SafeFileHandle.DangerousGetHandle()}");
            var nativeError = Assert.Throws<IOException>(() => File.ReadAllText(retired));
            Assert.Equal(3, nativeError.HResult);

            const int group = 77;
            var entries = Enumerable.Range(1, 6).Where(pid => pid != child.Id).Take(5).ToArray();
            WriteStat(entries[0], 'R', group);
            WriteStat(entries[1], 'S', group);
            WriteStat(entries[2], 'R', group + 1);
            WriteStat(entries[3], 'Z', group);
            Directory.CreateDirectory(Path.Combine(_procRoot, entries[4].ToString()));
            var self = Directory.CreateDirectory(Path.Combine(_procRoot, "self"));
            File.WriteAllText(Path.Combine(self.FullName, "stat"), "not a numeric proc entry");

            var members = ExecTool.GetLiveProcessGroupMembers(group, _procRoot);
            Assert.Equal(entries.Take(2), members.OrderBy(pid => pid));
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception cleanup) when (failure is not null)
            {
                throw new AggregateException("Proc observation and owned-child cleanup failed.", failure, cleanup);
            }
        }
    }

    [Fact]
    public void MalformedStatStillStopsGroupInspection()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_procRoot, "1"));
        File.WriteAllText(Path.Combine(directory.FullName, "stat"), "invalid process record");

        var failure = Assert.Throws<IOException>(() => ExecTool.GetLiveProcessGroupMembers(77, _procRoot));
        Assert.NotEqual(3, failure.HResult);
        Assert.Contains("invalid process record", failure.Message);
    }

    [Fact]
    public void StatReadFailureStillStopsGroupInspection()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_procRoot, "1", "stat"));
        var expected = Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(directory.FullName));

        var actual = Assert.Throws<UnauthorizedAccessException>(() => ExecTool.GetLiveProcessGroupMembers(77, _procRoot));
        Assert.Equal(expected.HResult, actual.HResult);
    }

    private void WriteStat(int pid, char state, int group)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_procRoot, pid.ToString()));
        File.WriteAllText(Path.Combine(directory.FullName, "stat"), $"{pid} (fixture) {state} 1 {group}");
    }

    public void Dispose() => Directory.Delete(_procRoot, recursive: true);
}
