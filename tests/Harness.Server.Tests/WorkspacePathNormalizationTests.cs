using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WorkspacePathNormalizationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-path-normalization", Guid.NewGuid().ToString("N"));
    private readonly string _agent = Guid.NewGuid().ToString("D");
    private readonly string _workspace;

    public WorkspacePathNormalizationTests()
    {
        _workspace = Path.Combine(_root, _agent);
        Directory.CreateDirectory(_workspace);
    }

    [Theory]
    [InlineData("/workspaces/{agent}/src/app.py", "src/app.py")]
    [InlineData("{server}/src/app.py", "src/app.py")]
    [InlineData("/workspaces/{agent}", ".")]
    [InlineData("/workspaces/{agent}/", ".")]
    [InlineData("{server}", ".")]
    [InlineData("/workspaces/{agent}/app/", "app")]
    [InlineData("/workspaces/{agent}/a/./b/../c.txt", "a/c.txt")]
    [InlineData("/workspaces/{agent}/.tmp/x", ".tmp/x")]
    public void AbsolutePathsNamingTheOwnWorkspaceBecomeRelativeWithANote(string input, string expected)
    {
        var path = Expand(input);

        var normalized = WorkspacePathNormalization.Normalize(path, _workspace, out var note);

        Assert.Equal(expected, normalized);
        Assert.NotNull(note);
        Assert.Contains(expected, note, StringComparison.Ordinal);
        Assert.Contains("workspace-relative", note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/app.py")]
    [InlineData("../outside")]
    [InlineData("/tmp/scratch.txt")]
    [InlineData("/workspaces/{other}/x")]
    [InlineData("/workspaces/{agent}/../{other}/x")]
    [InlineData("/workspaces/{agent}x/y")]
    [InlineData("/workspaces")]
    [InlineData("{server}/../{other}/x")]
    [InlineData("/app/index.html")]
    public void EverythingElseIsLeftForTheValidator(string input)
    {
        var path = Expand(input);

        Assert.Equal(path, WorkspacePathNormalization.Normalize(path, _workspace, out var note));
        Assert.Null(note);
    }

    [Fact]
    public void InvalidTextIsNotNormalized()
    {
        var path = $"/workspaces/{_agent}/a\0b";
        Assert.Equal(path, WorkspacePathNormalization.Normalize(path, _workspace, out var note));
        Assert.Null(note);
    }

    [Fact]
    public void OutsideMessageNamesTheVisibleRootAndScratchAlternative()
    {
        var message = WorkspacePathNormalization.OutsideWorkspaceMessage(_workspace);
        Assert.Contains($"/workspaces/{_agent}", message, StringComparison.Ordinal);
        Assert.Contains(".tmp/", message, StringComparison.Ordinal);
        Assert.Equal($"/workspaces/{_agent}", WorkspacePathNormalization.ExecVisibleRoot(_workspace + "/"));
    }

    [Fact]
    public async Task NormalizedPathsKeepSymlinkConfinement()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "private", new UTF8Encoding(false));
        Directory.CreateSymbolicLink(Path.Combine(_workspace, "link"), outside);

        var result = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments($"/workspaces/{_agent}/link/secret.txt", 1, null), _workspace);

        Assert.Equal(("error", "invalid_path", "link/secret.txt"), (result.Outcome, result.Code, result.Path));
        Assert.DoesNotContain("private", result.Content, StringComparison.Ordinal);
    }

    private string Expand(string value) => value
        .Replace("{agent}", _agent, StringComparison.Ordinal)
        .Replace("{other}", Guid.NewGuid().ToString("D"), StringComparison.Ordinal)
        .Replace("{server}", _workspace, StringComparison.Ordinal);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
