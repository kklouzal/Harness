using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Browser files of a worktree-rooted conversation: which files a result names, and how they reach the worktree
// (docs/browser.md). The run-loop proof is RunWorkerCodingCases.BrowserFilesOfACodingRunAreCopiedIntoTheWorktreeWhereItsFileToolsLook.
public sealed class PlaywrightWorktreeMirrorTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Path.GetTempPath(), "harness-playwright-mirror", Guid.NewGuid().ToString("N"))).FullName;
    private string Agent => Path.Combine(_root, "agent");
    private string Worktree => Path.Combine(_root, "worktrees", "conversation");

    public PlaywrightWorktreeMirrorTests()
    {
        Directory.CreateDirectory(Agent);
        Directory.CreateDirectory(Worktree);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static PlaywrightPageTool.Arguments Parse(string json)
    {
        Assert.True(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error), error);
        return arguments!;
    }

    private static PlaywrightPageResult Succeeded(string action, string text) =>
        new("succeeded", action, "default", JsonSerializer.SerializeToElement(text), null);

    [Fact]
    public void OutputFilesAreTheActionsPathAndTheFilesTheCliLinksToButNeverPageText()
    {
        // Production result shapes (2026-11-07/08 receipts).
        Assert.Equal([".playwright-cli/page-2026-11-08T02-13-19-798Z.png"], PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"screenshot","full_page":true}"""),
            Succeeded("screenshot", "- [Screenshot of full page](.playwright-cli/page-2026-11-08T02-13-19-798Z.png)")));
        // The path and the CLI's "./" link name one file.
        Assert.Equal(["meridian9-shot.png"], PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"screenshot","path":"meridian9-shot.png"}"""),
            Succeeded("screenshot", "- [Screenshot of full page](./meridian9-shot.png)")));
        Assert.Equal([".playwright-cli/video-a.webm", ".playwright-cli/video-a-1.webm"], PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"video_stop"}"""),
            Succeeded("video_stop", "- [Video](.playwright-cli/video-a.webm)\n- [Video](.playwright-cli/video-a-1.webm)")));
        // Files carrying the session's cookies or tokens are never selected: saved state, traces, a request's details.
        Assert.Empty(PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"state_save","path":"probeA/state.json"}"""), Succeeded("state_save", "- [Storage state](probeA/state.json)")));
        Assert.Empty(PlaywrightWorktreeMirror.OutputFiles(Parse("""{"action":"trace_stop"}"""),
            Succeeded("trace_stop", "- [Trace](.playwright-cli/traces/t.trace)\n- [Network log](.playwright-cli/traces/t.network)")));
        Assert.Empty(PlaywrightWorktreeMirror.OutputFiles(Parse("""{"action":"request","index":1,"path":"req.txt"}"""),
            Succeeded("request", "- [Request](req.txt)")));
        // video_start's path is saved by video_stop, which reports it then.
        Assert.Empty(PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"video_start","path":"clip.webm"}"""), Succeeded("video_start", "Video recording started.")));
        // Page-controlled text is never read for paths; evaluate's own output path still counts.
        Assert.Empty(PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"evaluate","code":"document.title"}"""), Succeeded("evaluate", "[x](secret.txt)")));
        Assert.Equal(["out/title.json"], PlaywrightWorktreeMirror.OutputFiles(
            Parse("""{"action":"evaluate","code":"document.title","path":"out/title.json"}"""), Succeeded("evaluate", "[x](secret.txt)")));
        Assert.Empty(PlaywrightWorktreeMirror.OutputFiles(Parse("""{"action":"screenshot","path":"a.png"}"""),
            new PlaywrightPageResult("failed", "screenshot", "default", null, "boom")));
    }

    [Fact]
    public async Task SavedStateIsNotCopiedAndItsResultSaysWhereItStays()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(Agent, "probeA"));
        await File.WriteAllTextAsync(Path.Combine(Agent, "probeA", "state.json"), "{\"cookies\":[]}", token);
        var outcome = await PlaywrightWorktreeMirror.MirrorAsync(Agent, Worktree,
            Parse("""{"action":"state_save","path":"probeA/state.json"}"""),
            Succeeded("state_save", "- [Storage state](probeA/state.json)"), null, token);
        Assert.Empty(outcome!.Paths);
        Assert.Empty(outcome.Failures);
        Assert.False(Directory.Exists(Path.Combine(Worktree, ".playwright-cli")));
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            Succeeded("state_save", "- [Storage state](probeA/state.json)"), mirror: outcome));
        Assert.False(payload.TryGetProperty("worktree_path", out _));
        Assert.False(payload.TryGetProperty("mirror_error", out _));
        Assert.Equal(PlaywrightWorktreeMirror.CredentialsNote, payload.GetProperty("worktree_note").GetString());
    }

    [Fact]
    public void MirrorPathsKeepTheRelativePathUnderPlaywrightCli()
    {
        Assert.Equal(".playwright-cli/shots/full.png", PlaywrightWorktreeMirror.MirrorPath("shots/full.png"));
        Assert.Equal(".playwright-cli/page.png", PlaywrightWorktreeMirror.MirrorPath(".playwright-cli/page.png"));
        Assert.Equal(".playwright-cli/.playwright-cli-x/a.png", PlaywrightWorktreeMirror.MirrorPath(".playwright-cli-x/a.png"));
        Assert.Equal("shot.png", PlaywrightWorktreeMirror.Normalize("./shot.png"));
        Assert.Null(PlaywrightWorktreeMirror.Normalize("../outside.png"));
        Assert.Null(PlaywrightWorktreeMirror.Normalize("/workspaces/agent/shot.png"));
    }

    [Fact]
    public async Task ACopyReplacesTheEarlierOneAndAFailureIsReportedWithoutFailingTheAction()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Workspace file access requires Linux openat2.");
        var token = TestContext.Current.CancellationToken;
        var arguments = Parse("""{"action":"screenshot","path":"shots/full.png"}""");
        var result = Succeeded("screenshot", "- [Screenshot of viewport](shots/full.png)");
        Directory.CreateDirectory(Path.Combine(Agent, "shots"));
        foreach (var bytes in new byte[][] { [1, 2, 3], [9] })
        {
            await File.WriteAllBytesAsync(Path.Combine(Agent, "shots", "full.png"), bytes, token);
            var outcome = await PlaywrightWorktreeMirror.MirrorAsync(Agent, Worktree, arguments, result, null, token);
            Assert.Equal([".playwright-cli/shots/full.png"], outcome!.Paths);
            Assert.Empty(outcome.Failures);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(Worktree, ".playwright-cli", "shots", "full.png"), token));
        }

        // A missing source and a symbolic link (on either side) are reported, never followed.
        File.Delete(Path.Combine(Agent, "shots", "full.png"));
        File.CreateSymbolicLink(Path.Combine(Agent, "shots", "full.png"), "/etc/hostname");
        var linked = await PlaywrightWorktreeMirror.MirrorAsync(Agent, Worktree, arguments, result, null, token);
        Assert.Empty(linked!.Paths);
        Assert.StartsWith("shots/full.png: ", Assert.Single(linked.Failures));
        Assert.Equal([9], await File.ReadAllBytesAsync(Path.Combine(Worktree, ".playwright-cli", "shots", "full.png"), token));

        File.Delete(Path.Combine(Agent, "shots", "full.png"));
        await File.WriteAllBytesAsync(Path.Combine(Agent, "shots", "full.png"), [7], token);
        Directory.Delete(Path.Combine(Worktree, ".playwright-cli"), recursive: true);
        Directory.CreateDirectory(Path.Combine(_root, "elsewhere"));
        Directory.CreateSymbolicLink(Path.Combine(Worktree, ".playwright-cli"), Path.Combine(_root, "elsewhere"));
        var redirected = await PlaywrightWorktreeMirror.MirrorAsync(Agent, Worktree, arguments, result, null, token);
        Assert.Single(redirected!.Failures);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "elsewhere")));

        // The receipt keeps the action's success and says what was not copied.
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(result, mirror: redirected));
        Assert.Equal("succeeded", payload.GetProperty("status").GetString());
        Assert.StartsWith("Not copied into the worktree", payload.GetProperty("mirror_error").GetString());
        Assert.False(payload.TryGetProperty("worktree_path", out _));
        Assert.Contains("workspace path", payload.GetProperty("guidance").GetString());

        var mirrored = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(result,
            mirror: new([".playwright-cli/shots/full.png"], [])));
        Assert.Equal(".playwright-cli/shots/full.png", mirrored.GetProperty("worktree_path").GetString());
        Assert.Contains("worktree_path", mirrored.GetProperty("guidance").GetString());
        Assert.False(mirrored.TryGetProperty("mirror_error", out _));
    }
}
