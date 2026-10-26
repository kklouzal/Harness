using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProjectInstructionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-project-instructions", Guid.NewGuid().ToString("N"));

    public ProjectInstructionsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AgentsMdTakesPrecedenceAndClaudeMdIsOnlyTheFallback()
    {
        Assert.Null(await ReadRootAsync());
        await File.WriteAllTextAsync(Path.Combine(_root, "CLAUDE.md"), "claude rules\n");
        var fallback = await ReadRootAsync();
        Assert.Equal(("CLAUDE.md", "claude rules\n"), (fallback!.Path, fallback.Content));
        Assert.Contains("Source: CLAUDE.md at the workspace root (no AGENTS.md exists).",
            ProjectInstructions.NextRootFrame(null, fallback)!.Content, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), "agents rules\n");
        var primary = await ReadRootAsync();
        Assert.Equal(("AGENTS.md", "agents rules\n", 0L, (string?)null),
            (primary!.Path, primary.Content, primary.OmittedBytes, primary.Problem));
        var frame = ProjectInstructions.NextRootFrame(null, primary)!.Content;
        Assert.StartsWith("[Harness project instructions]\nSource: AGENTS.md at the workspace root.\n", frame, StringComparison.Ordinal);
        Assert.Contains("user's project instructions", frame, StringComparison.Ordinal);
        Assert.Contains("system prompt and Harness rules take precedence", frame, StringComparison.Ordinal);
        Assert.Contains("\n\nagents rules\n[/Harness project instructions]", frame, StringComparison.Ordinal);
        Assert.DoesNotContain("claude rules", frame, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedFilesAreCutAtACodePointWithTheOmittedByteCount()
    {
        // A three-byte character straddles the bound; it is omitted whole, never split.
        var prefix = new string('a', ProjectInstructions.MaximumContentBytes - 1);
        var text = prefix + "€" + new string('b', 100);
        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), text, new UTF8Encoding(false));
        var source = await ReadRootAsync();

        Assert.Equal(prefix, source!.Content);
        Assert.Equal(Encoding.UTF8.GetByteCount(text) - Encoding.UTF8.GetByteCount(prefix), source.OmittedBytes);
        var frame = ProjectInstructions.NextRootFrame(null, source)!.Content;
        Assert.Contains($"[Harness omitted the remaining {source.OmittedBytes} bytes of AGENTS.md; read it with file_read when they matter.]",
            frame, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(frame) <= ProjectInstructions.MaximumFrameBytes);

        // Exactly at the bound is whole, with no truncation notice.
        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), new string('c', ProjectInstructions.MaximumContentBytes));
        var exact = await ReadRootAsync();
        Assert.Equal(0, exact!.OmittedBytes);
        Assert.DoesNotContain("omitted", ProjectInstructions.NextRootFrame(null, exact)!.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ByteOrderMarkIsNotDeliveredAsText()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "AGENTS.md"), [0xef, 0xbb, 0xbf, (byte)'x']);
        Assert.Equal("x", (await ReadRootAsync())!.Content);
    }

    [Theory]
    [InlineData(new byte[] { (byte)'a', 0xff, (byte)'b' }, "it is not valid UTF-8 text")]
    [InlineData(new byte[] { (byte)'a', 0xe2, 0x82 }, "it is not valid UTF-8 text")]
    [InlineData(new byte[] { (byte)'a', 0, (byte)'b' }, "it contains a NUL character")]
    public async Task InvalidTextProducesADiagnosticFrameNotSilence(byte[] bytes, string problem)
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "AGENTS.md"), bytes);
        await File.WriteAllTextAsync(Path.Combine(_root, "CLAUDE.md"), "fallback must not be used\n");
        var source = await ReadRootAsync();

        Assert.Equal(("AGENTS.md", (string?)null, problem), (source!.Path, source.Content, source.Problem));
        var frame = ProjectInstructions.NextRootFrame(null, source)!.Content;
        Assert.Equal($"[Harness project instructions unavailable]\nAGENTS.md at the workspace root was not delivered: {problem}. " +
            "Harness reads it again at the next run; tell the user if it needs fixing.\n[/Harness project instructions]", frame);
    }

    [Fact]
    public async Task SymlinksAreRejectedLikeFileToolsWithoutFallingBack()
    {
        var outside = Path.Combine(Path.GetTempPath(), "harness-project-instructions-outside-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(outside, "outside secret\n");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "AGENTS.md"), outside);
            await File.WriteAllTextAsync(Path.Combine(_root, "CLAUDE.md"), "fallback\n");
            var source = await ReadRootAsync();
            Assert.Equal("AGENTS.md", source!.Path);
            Assert.Null(source.Content);
            Assert.StartsWith("it is a symbolic link", source.Problem, StringComparison.Ordinal);
            Assert.DoesNotContain("outside secret", ProjectInstructions.NextRootFrame(null, source)!.Content, StringComparison.Ordinal);

            // A directory named AGENTS.md exists, so it is a diagnostic too.
            File.Delete(Path.Combine(_root, "AGENTS.md"));
            Directory.CreateDirectory(Path.Combine(_root, "AGENTS.md"));
            var directory = await ReadRootAsync();
            Assert.Equal("AGENTS.md", directory!.Path);
            Assert.StartsWith("it could not be read safely", directory.Problem, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task FramesAreBaselinesThenFullUpdatesOnlyWhenTheDeliveredStateChanges()
    {
        Assert.Null(ProjectInstructions.NextRootFrame(null, null));
        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), "one\n");
        var first = ProjectInstructions.NextRootFrame(null, await ReadRootAsync())!;
        Assert.StartsWith("[Harness project instructions]\n", first.Content, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", first.SourceSha256);
        Assert.Null(ProjectInstructions.NextRootFrame(first.SourceSha256, await ReadRootAsync()));

        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), "two\n");
        var update = ProjectInstructions.NextRootFrame(first.SourceSha256, await ReadRootAsync())!;
        Assert.StartsWith("[Harness project instructions updated]\nAGENTS.md at the workspace root changed since it was " +
            "delivered earlier in this context; this content replaces those project instructions in full.\n", update.Content, StringComparison.Ordinal);
        Assert.EndsWith("\n\ntwo\n[/Harness project instructions]", update.Content, StringComparison.Ordinal);
        Assert.NotEqual(first.SourceSha256, update.SourceSha256);

        // Bytes past the bound never reach the model, so they are not a change by themselves.
        var large = new string('x', ProjectInstructions.MaximumContentBytes);
        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), large + "tail-1");
        var bounded = ProjectInstructions.NextRootFrame(update.SourceSha256, await ReadRootAsync())!;
        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), large + "tail-2");
        Assert.Null(ProjectInstructions.NextRootFrame(bounded.SourceSha256, await ReadRootAsync()));

        File.Delete(Path.Combine(_root, "AGENTS.md"));
        var removed = ProjectInstructions.NextRootFrame(bounded.SourceSha256, await ReadRootAsync())!;
        Assert.Equal("[Harness project instructions updated]\nNo AGENTS.md or CLAUDE.md exists at the workspace root any more; " +
            "the project instructions delivered earlier in this context no longer apply.\n[/Harness project instructions]", removed.Content);
        Assert.Null(ProjectInstructions.NextRootFrame(removed.SourceSha256, null));
    }

    [Theory]
    [InlineData("a/b/c.txt", false, new[] { "a/b", "a" })]
    [InlineData("a/b", true, new[] { "a/b", "a" })]
    [InlineData("./a/../a/b/c.txt", false, new[] { "a/b", "a" })]
    [InlineData("c.txt", false, new string[0])]
    [InlineData(".", true, new string[0])]
    [InlineData("../outside/c.txt", false, new string[0])]
    public void NestedDirectoriesWalkUpToButExcludingTheRoot(string path, bool directory, string[] expected) =>
        Assert.Equal(expected, ProjectInstructions.NestedDirectories(_root, path, directory));

    [Fact]
    public async Task ThirdPartyAndIgnoredDirectoriesAreNotTheUsersProject()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "node_modules", "pkg", "lib"));
        Directory.CreateDirectory(Path.Combine(_root, "vendor", "dep"));
        Directory.CreateDirectory(Path.Combine(_root, "keep", "inner"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".gitignore"), "/vendor/\nkeep/inner/\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "src", ".gitignore"), "!node_modules/\n");

        Assert.Equal(["src"], await Owned("src/node_modules/pkg/lib/x.js"));
        Assert.Empty(await Owned("vendor/dep/x.c"));
        Assert.Equal(["keep"], await Owned("keep/inner/x.txt"));
        Assert.Equal(["keep"], await Owned("keep/x.txt"));

        Task<IReadOnlyList<string>> Owned(string path) => ProjectInstructions.ProjectOwnedDirectoriesAsync(
            _root, ProjectInstructions.NestedDirectories(_root, path, false), CancellationToken.None);
    }

    [Fact]
    public async Task SubmodulesAndNestedRepositoriesAreNotTheUsersProject()
    {
        // A submodule checkout has a .git file; a nested clone has a .git directory.
        Directory.CreateDirectory(Path.Combine(_root, "third_party", "lib", "src"));
        await File.WriteAllTextAsync(Path.Combine(_root, "third_party", "lib", ".git"), "gitdir: ../../.git/modules/lib\n");
        Directory.CreateDirectory(Path.Combine(_root, "tools", "clone", ".git"));
        Directory.CreateDirectory(Path.Combine(_root, "tools", "clone", "x"));

        Assert.Equal(["third_party"], await Owned("third_party/lib/src/a.c"));
        Assert.Equal(["tools"], await Owned("tools/clone/x/a.c"));
        Assert.Equal(["third_party"], await Owned("third_party/b.c"));

        Task<IReadOnlyList<string>> Owned(string path) => ProjectInstructions.ProjectOwnedDirectoriesAsync(
            _root, ProjectInstructions.NestedDirectories(_root, path, false), CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReloadRendersInstructionsInsideTheStatusExactlyAsFirstSent(bool systemRole)
    {
        var earlier = Guid.NewGuid();
        var input = Guid.NewGuid();
        const string status = "[Harness context status]\nRuntime: test.\n[/Harness context status]";
        const string instructions = "[Harness project instructions]\nrules\n[/Harness project instructions]";
        List<HarnessMessage> history =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("earlier request").WithSource(earlier),
            HarnessMessage.Assistant("earlier answer"),
            HarnessMessage.User("current request").WithSource(input)
        ];
        RuntimeStatusFrame instructionFrame = new(input, false, instructions, RuntimeFrameKind.ProjectInstructions, new string('0', 64));

        var live = RuntimeStatusFrames.ProjectInstructionsOnly(history, [instructionFrame]);
        Assert.True(RuntimeStatusFrames.TryProject(live, status, systemRole, input, out var sent));
        var reloaded = RuntimeStatusFrames.Project(history, [new(input, systemRole, status), instructionFrame]);

        Assert.Equal(Wire(sent), Wire(reloaded));
        var carrier = Assert.Single(reloaded, message => message.Content?.Contains(instructions, StringComparison.Ordinal) == true);
        Assert.Equal(HarnessMessageKind.User, carrier.Kind);
        Assert.EndsWith(instructions + "\n\ncurrent request", carrier.Content, StringComparison.Ordinal);
        // The native continuation input carries the instruction frame but never the status.
        var native = RuntimeStatusFrames.ProjectInstructionsOnly([history[^1]], [new(input, systemRole, status), instructionFrame]);
        Assert.Equal(instructions + "\n\ncurrent request", Assert.Single(native).Content);
    }

    private Task<ProjectInstructions.Source?> ReadRootAsync() =>
        ProjectInstructions.ReadAsync(_root, ".", CancellationToken.None);

    private static string[] Wire(IReadOnlyList<HarnessMessage> messages) =>
        OpenAiChatMessageTranslator.Translate(messages).Select(item => JsonSerializer.Serialize(item)).ToArray();
}
