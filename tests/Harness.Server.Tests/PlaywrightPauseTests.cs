using System.Diagnostics;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Pages nobody uses are paused, and nothing that still needs a page meets a paused one.</summary>
public sealed class PlaywrightPauseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("harness-pause-").FullName;
    private readonly Guid _agent = Guid.NewGuid();
    private readonly Guid _conversation = Guid.NewGuid();
    private readonly List<(string Session, bool Paused)> _changes = [];
    private bool _refuse;
    private Func<Task>? _whilePausing;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private PlaywrightSessionManager Manager() => new(new OwnerWorkspace(_root), startSweeper: false,
        runner: (_, _, arguments, _) => Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action,
            PlaywrightPageTool.SessionLabel(arguments), null, null)),
        setPaused: async (_, session, paused) =>
        {
            _changes.Add((session, paused));
            if (_whilePausing is not null) await _whilePausing();
            return paused && !_refuse;
        });

    private static PlaywrightPageTool.Arguments Parse(string json)
    {
        Assert.True(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error), error);
        return arguments!;
    }

    private Task<PlaywrightPageResult> Act(PlaywrightSessionManager manager, string json, Guid? conversation = null) =>
        manager.ExecuteAsync(_agent, conversation ?? _conversation, Parse(json), default);

    private static DateTimeOffset After(double minutes) => DateTimeOffset.UtcNow + TimeSpan.FromMinutes(minutes);

    [Fact]
    public async Task AnUnusedPageIsPausedOnceAndTheFirstActionAfterwardsSaysSo()
    {
        await using var manager = Manager();
        await Act(manager, """{"action":"open","url":"https://example.com"}""");
        await manager.PauseIdleAsync(After(1.9), default);
        Assert.Empty(_changes);
        await manager.PauseIdleAsync(After(2.1), default);
        await manager.PauseIdleAsync(After(3), default);
        Assert.Equal([("", true)], _changes);

        Assert.Equal(PlaywrightSessionManager.PausedNote, (await Act(manager, """{"action":"snapshot"}""")).Note);
        Assert.Null((await Act(manager, """{"action":"snapshot"}""")).Note);
        await manager.PauseIdleAsync(After(2.1), default);
        Assert.Equal([("", true), ("", true)], _changes);
        Assert.Null((await Act(manager, """{"action":"snapshot"}""")).Note);
    }

    [Fact]
    public async Task OpeningAnotherPageInAPausedSessionDoesNotCallThatPagePaused()
    {
        await using var manager = Manager();
        await Act(manager, """{"action":"open"}""");
        await manager.PauseIdleAsync(After(3), default);
        Assert.Null((await Act(manager, """{"action":"open"}""")).Note);
        await manager.PauseIdleAsync(After(3), default);
        Assert.Equal(PlaywrightSessionManager.PausedNote, (await Act(manager, """{"action":"snapshot"}""")).Note);
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("close")]
    public async Task ASessionUsedOrClosedWhileAnotherIsBeingPausedIsLeftAlone(string action)
    {
        await using var manager = Manager();
        var other = Guid.NewGuid();
        await Act(manager, """{"action":"open","session":"first"}""");
        await Act(manager, """{"action":"open","session":"second"}""", other);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var before = DateTimeOffset.UtcNow;
        _whilePausing = () => Act(manager, $$"""{"action":"{{action}}","session":"second"}""", other)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await manager.PauseIdleAsync(before + PlaywrightSessionManager.PauseAfter, default);
        Assert.Equal([("first", true)], _changes);
        Assert.Equal(action == "close" ? 1 : 2, manager.LiveSessionCount);
    }

    [Fact]
    public async Task SessionsOfOneConversationArePausedTogether()
    {
        await using var manager = Manager();
        var other = Guid.NewGuid();
        await Act(manager, """{"action":"open","session":"host"}""");
        await Act(manager, """{"action":"open","session":"guest"}""");
        await Act(manager, """{"action":"open","session":"alone"}""", other);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var before = DateTimeOffset.UtcNow;
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await Act(manager, """{"action":"snapshot","session":"guest"}""");
        // The host is idle long enough by itself, but its conversation is not.
        await manager.PauseIdleAsync(before + PlaywrightSessionManager.PauseAfter, default);
        Assert.Equal([("alone", true)], _changes);
        await manager.PauseIdleAsync(After(2.1), default);
        Assert.Equal(["alone", "guest", "host"], _changes.Select(change => change.Session).Order());
    }

    [Theory]
    [InlineData("video")]
    [InlineData("trace")]
    public async Task ARecordedPageKeepsRunning(string recording)
    {
        await using var manager = Manager();
        await Act(manager, """{"action":"open"}""");
        await Act(manager, $$"""{"action":"{{recording}}_start"}""");
        await manager.PauseIdleAsync(After(10), default);
        Assert.Empty(_changes);
        await Act(manager, $$"""{"action":"{{recording}}_stop"}""");
        await manager.PauseIdleAsync(After(10), default);
        Assert.Equal([("", true)], _changes);
    }

    [Fact]
    public async Task APageThatCannotBePausedIsTriedAgainAfterAnotherIdlePeriod()
    {
        await using var manager = Manager();
        _refuse = true;
        await Act(manager, """{"action":"open"}""");
        await manager.PauseIdleAsync(After(3), default);
        await manager.PauseIdleAsync(After(4), default);
        Assert.Single(_changes);
        await manager.PauseIdleAsync(After(5.1), default);
        Assert.Equal(2, _changes.Count);
        Assert.Null((await Act(manager, """{"action":"snapshot"}""")).Note);
    }

    [Fact]
    public async Task ADirectCliCommandResumesThePagesOfItsAgent()
    {
        await using var manager = Manager();
        await Act(manager, """{"action":"open"}""");
        await manager.PauseIdleAsync(After(3), default);
        var workspace = Path.Combine(_root, _agent.ToString("D"));
        var markers = Directory.CreateDirectory(Path.Combine(workspace, ".playwright")).FullName;

        // A command line that names the CLI, as the image's wrapper becomes one with its process ID kept.
        using var cli = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "read line", "playwright-cli"]) { RedirectStandardInput = true })!;
        try
        {
            File.WriteAllText(Path.Combine(markers, "direct-not-a-process"), "");
            File.WriteAllText(Path.Combine(markers, $"direct-{Environment.ProcessId}"), "");
            Assert.False(PlaywrightDirectUse.IsActive(workspace));
            File.WriteAllText(Path.Combine(markers, $"direct-{cli.Id}"), "");
            Assert.True(PlaywrightDirectUse.IsActive(workspace));
            await manager.PauseIdleAsync(After(4), default);
            await manager.PauseIdleAsync(After(9), default);
            Assert.Equal([("", true), ("", false)], _changes);
        }
        finally
        {
            cli.StandardInput.Close();
            await cli.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        await manager.PauseIdleAsync(After(10), default);
        Assert.Equal(2, _changes.Count);
        await manager.PauseIdleAsync(After(11.1), default);
        Assert.Equal(("", true), _changes[^1]);
    }

    [Fact]
    public async Task ClosedAndExpiredSessionsAreNotPaused()
    {
        await using var manager = Manager();
        await Act(manager, """{"action":"open"}""");
        await manager.PauseIdleAsync(After(3), default);
        await manager.SweepIdleAsync(After(31), default);
        await manager.PauseIdleAsync(After(32), default);
        Assert.Single(_changes);
        Assert.Equal(0, manager.LiveSessionCount);
    }
}
