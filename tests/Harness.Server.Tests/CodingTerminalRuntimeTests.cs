using System.Diagnostics;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Window retention of the sidecar's PTY sessions (user project terminals) on the managed path:
/// absolute offsets past the retained size, the dropped prefix, UTF-8 boundaries, control replies
/// without output copies, and the boundary validation of the new wire field.
/// </summary>
public sealed class CodingTerminalRuntimeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProcessStartInfo HelperInfo(string script)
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
        info.ArgumentList.Add(script);
        return info;
    }

    private static Process Helper(string script)
    {
        var process = new Process { StartInfo = HelperInfo(script), EnableRaisingEvents = true };
        Assert.True(process.Start());
        return process;
    }

    // Writes the payload, then serves frames until terminate: input is echoed, resize ignored.
    private static string Writer(string payloadExpression) => $$"""
        import sys
        sys.stdout.buffer.write({{payloadExpression}})
        sys.stdout.buffer.flush()
        while True:
            header = sys.stdin.buffer.read(5)
            if len(header) < 5:
                break
            payload = sys.stdin.buffer.read(int.from_bytes(header[1:5], "big"))
            if header[0] == 1:
                sys.stdout.buffer.write(payload)
                sys.stdout.buffer.flush()
            elif header[0] == 3:
                break
        print("{{InteractiveSession.CleanupConfirmedMarker}}", file=sys.stderr)
        """;

    private static async Task WaitForBytesAsync(InteractiveSession session, long total)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (session.Summary().OutputBytes < total)
            await Task.Delay(20, timeout.Token);
    }

    private static async Task<(long Start, string Text)> ReadAllAsync(InteractiveSession session, long offset)
    {
        var text = new StringBuilder();
        long? start = null;
        while (true)
        {
            var result = await session.ReadAsync(offset, 0, Token);
            Assert.True(result.StartOffset >= offset);
            if (start is null) start = result.StartOffset;
            else Assert.Equal(offset, result.StartOffset);
            text.Append(result.Output);
            offset = result.NextOffset;
            if (!result.HasMore) return (start.Value, text.ToString());
        }
    }

    [Fact]
    public async Task WindowRetentionKeepsTheNewestOutputAtAbsoluteOffsetsAndKeepsRunning()
    {
        const int lines = 300_000;
        const int total = lines * 11; // "%010d\n"
        await using var session = new InteractiveSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "writer", 24, 80,
            Helper(Writer($"b''.join(b'%010d\\n' % i for i in range({lines}))")), retention: InteractiveRetention.Window);
        session.Start();
        await WaitForBytesAsync(session, total);

        var summary = session.Summary();
        Assert.Equal("running", summary.Status);
        Assert.Equal(InteractiveRetention.Window, summary.Retention);
        Assert.Equal(total, summary.OutputBytes);
        var (start, text) = await ReadAllAsync(session, 0);
        var retained = total - start;
        Assert.InRange(retained, ExecInteractiveTool.MaxSessionOutputBytes / 2 - 8192, ExecInteractiveTool.MaxSessionOutputBytes);
        var expected = Encoding.ASCII.GetString(Enumerable.Range(0, lines)
            .SelectMany(index => Encoding.ASCII.GetBytes($"{index:D10}\n")).Skip((int)start).ToArray());
        Assert.Equal(expected, text);
        // A cursor inside the window continues exactly; one past the end is refused.
        var resumed = await session.ReadAsync(total - 11, 0, Token);
        Assert.Equal(total - 11, resumed.StartOffset);
        Assert.Equal($"{lines - 1:D10}\n", resumed.Output);
        Assert.Equal("execution_failed", (await session.ReadAsync(total + 1, 0, Token)).Status);
    }

    [Fact]
    public async Task BoundedRetentionStillEndsTheSessionAtItsLimit()
    {
        await using var session = new InteractiveSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "writer", 24, 80,
            Helper(Writer($"b'x' * {ExecInteractiveTool.MaxSessionOutputBytes + 10}")));
        session.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (session.Summary().Status == "running") await Task.Delay(20, timeout.Token);
        var summary = session.Summary();
        Assert.Equal("output_limit_exceeded", summary.Status);
        Assert.Equal(InteractiveRetention.Bounded, summary.Retention);
        Assert.Equal(ExecInteractiveTool.MaxSessionOutputBytes, summary.OutputBytes);
    }

    [Fact]
    public async Task WindowCutsStartOnAUtf8ScalarBoundary()
    {
        const int count = 400_000; // 1.2 MB of three-byte scalars
        await using var session = new InteractiveSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "writer", 24, 80,
            Helper(Writer($"'€'.encode() * {count}")), retention: InteractiveRetention.Window);
        session.Start();
        await WaitForBytesAsync(session, count * 3L);
        var (start, text) = await ReadAllAsync(session, 0);
        Assert.True(start > 0);
        Assert.Equal(0, start % 3);
        Assert.Equal(new string('€', (int)((count * 3L - start) / 3)), text);
    }

    [Fact]
    public async Task WindowInteractionForwardsInputWithoutCopyingOutputIntoTheReply()
    {
        await using var session = new InteractiveSession(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "writer", 24, 80,
            Helper(Writer("b'banner\\n'")), retention: InteractiveRetention.Window);
        session.Start();
        await WaitForBytesAsync(session, 7);
        var reply = await session.InteractAsync(new ExecInteractiveTool.Arguments(
            "interact", null, session.SessionId, null, "6869", false, 0, null, null), Token);
        Assert.Equal("running", reply.Status);
        Assert.Equal("", reply.Output);
        await WaitForBytesAsync(session, 9);
        Assert.Equal("banner\nhi", (await ReadAllAsync(session, 0)).Text);
    }

    [Fact]
    public async Task ManagerStartsWindowSessionsOnlyWhenAskedAndListsTheirRetention()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        await using var manager = new InteractiveSessionManager(scopes, (_, _, _, _) => HelperInfo(Writer("b''")));
        var agent = Guid.NewGuid();
        var window = Guid.NewGuid();
        var bounded = Guid.NewGuid();
        var start = new ExecInteractiveTool.Arguments("start", "shell", null, null, null, false, 0, 24, 80);
        Assert.Equal("running", (await manager.ExecuteAsync(agent, window, Path.GetTempPath(), start, 1, Token,
            scopes.State().Fence, retention: InteractiveRetention.Window)).Status);
        Assert.Equal("running", (await manager.ExecuteAsync(agent, bounded, Path.GetTempPath(), start, 1, Token,
            scopes.State().Fence)).Status);
        Assert.Equal(InteractiveRetention.Window, Assert.Single(manager.List(agent, window)).Retention);
        Assert.Equal(InteractiveRetention.Bounded, Assert.Single(manager.List(agent, bounded)).Retention);
        Assert.Equal("execution_failed", (await manager.ExecuteAsync(agent, Guid.NewGuid(), Path.GetTempPath(), start, 1, Token,
            scopes.State().Fence, retention: "ring")).Status);
        Assert.Equal(1, await manager.CloseRunAsync(agent, window));
        Assert.Equal(1, await manager.CloseRunAsync(agent, bounded));
    }

    [Fact]
    public void RuntimeValidationAcceptsRetentionOnlyOnStartAndWindowOffsetsOnReads()
    {
        var agent = Guid.NewGuid();
        var start = new InteractiveRuntimeRequest("start", agent, Guid.NewGuid(), "shell", null, null, null, null, null, 0,
            24, 80, 1, new(Guid.NewGuid(), 1), ExecRootDescriptor.Agent(TestWorkspaces.Owner, agent), InteractiveRetention.Window);
        Assert.Equal("start", ExecRuntimeHost.ValidateInteractive(start)!.Action);
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(start with { Retention = "ring" }));
        var read = new InteractiveRuntimeRequest("read", agent, Guid.NewGuid(), null, Guid.NewGuid(), null, null, null,
            5L * ExecInteractiveTool.MaxSessionOutputBytes, 0, null, null, null);
        Assert.Null(ExecRuntimeHost.ValidateInteractive(read));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(read with { Offset = -1 }));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(read with { Retention = InteractiveRetention.Window }));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidateInteractive(new InteractiveRuntimeRequest(
            "interact", agent, Guid.NewGuid(), null, Guid.NewGuid(), null, "61", null, null, 0, null, null, null,
            Retention: InteractiveRetention.Window)));
    }
}
