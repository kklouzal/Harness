using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

public sealed class NativeProcessSignalsTests
{
    [Fact]
    public async Task KillsTheStampedProcessAndItsDescendantsThroughPinnedHandles()
    {
        using var process = StartStamped("/bin/sh", "-c", "sleep 60 & sleep 60 & wait");
        var children = await WaitForChildrenAsync(process.Id, 2);
        Assert.True(NativeProcessSignals.KillTree(process));
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var child in children) await WaitUntilGoneAsync(child);
    }

    [Fact]
    public async Task AProcessWithoutTheStartedIdentityIsNeverSignaled()
    {
        using var process = StartStamped("/bin/sleep", "60");
        try
        {
            // The same PID with another identity stands for a reused PID.
            Assert.False(NativeProcessSignals.KillTree(process.Id, "00000000000000000000000000000000"));
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(process.HasExited);
        }
        finally
        {
            Assert.True(NativeProcessSignals.KillTree(process));
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task AnExitedProcessIsReportedWithoutSignaling()
    {
        using var process = StartStamped("/bin/true");
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(NativeProcessSignals.KillTree(process));
    }

    [Fact]
    public async Task AnUnstampedLaunchCannotBeSignaled()
    {
        var start = new ProcessStartInfo("/bin/sleep") { UseShellExecute = false };
        start.ArgumentList.Add("60");
        using var process = Process.Start(start)!;
        try
        {
            Assert.Throws<InvalidOperationException>(() => NativeProcessSignals.KillTree(process));
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static Process StartStamped(string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName) { UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        NativeProcessSignals.Stamp(start);
        return Process.Start(start)!;
    }

    private static async Task<int[]> WaitForChildrenAsync(int parent, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var children = Directory.EnumerateDirectories("/proc")
                .Select(path => int.TryParse(Path.GetFileName(path), out var id) ? id : 0)
                .Where(id => id > 0 && Parent(id) == parent).ToArray();
            if (children.Length >= count) return children;
            Assert.True(DateTime.UtcNow < deadline, "The fixture's children did not start.");
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntilGoneAsync(int id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (State(id) is { } state && state != 'Z')
        {
            Assert.True(DateTime.UtcNow < deadline, $"Descendant {id} survived the tree kill.");
            await Task.Delay(20);
        }
    }

    private static string? Stat(int id)
    {
        try { return File.ReadAllText($"/proc/{id}/stat"); }
        catch (IOException) { return null; }
    }

    private static int? Parent(int id) =>
        Stat(id) is { } stat && stat[(stat.LastIndexOf(')') + 2)..].Split(' ') is { Length: > 1 } fields
            && int.TryParse(fields[1], out var parent) ? parent : null;

    private static char? State(int id) =>
        Stat(id) is { } stat ? stat[stat.LastIndexOf(')') + 2] : null;
}
