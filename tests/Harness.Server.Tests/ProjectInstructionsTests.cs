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

    // A subagent member reads a directory's SUBAGENTS.md in place of its AGENTS.md (or CLAUDE.md), with the same bound; without
    // one its frame is the root's byte for byte (cache sharing). Roots never read SUBAGENTS.md.
    [Fact]
    public async Task MembersReadSubagentsMdInPlaceOfAgentsMdAndOtherwiseWhatTheRootReads()
    {
        const string authority = "These are the user's project instructions for this workspace; follow them for work here. The agent's " +
            "system prompt and Harness rules take precedence where they conflict. Harness delivers this file once per context and sends an " +
            "update when it changes.\n\n";
        Task<ProjectInstructions.Source?> Member(string directory = ".") =>
            ProjectInstructions.ReadAsync(_root, directory, CancellationToken.None, member: true);
        await File.WriteAllTextAsync(Path.Combine(_root, "CLAUDE.md"), "claude rules\n");
        Assert.Equal(await ReadRootAsync(), await Member());
        Assert.Equal("[Harness project instructions]\nSource: CLAUDE.md at the workspace root (no AGENTS.md exists).\n" + authority +
            "claude rules\n[/Harness project instructions]", ProjectInstructions.NextRootFrame(null, await Member())!.Content);

        await File.WriteAllTextAsync(Path.Combine(_root, "AGENTS.md"), "agents rules\n");
        var root = await ReadRootAsync();
        Assert.Equal(root, await Member());
        Assert.Equal("[Harness project instructions]\nSource: AGENTS.md at the workspace root.\n" + authority +
            "agents rules\n[/Harness project instructions]", ProjectInstructions.NextRootFrame(null, root)!.Content);

        await File.WriteAllTextAsync(Path.Combine(_root, "SUBAGENTS.md"), "member rules\n");
        Assert.Equal("AGENTS.md", (await ReadRootAsync())!.Path);
        var member = await Member();
        Assert.Equal(("SUBAGENTS.md", "member rules\n"), (member!.Path, member.Content));
        var frame = ProjectInstructions.NextRootFrame(null, member)!;
        Assert.Equal("[Harness project instructions]\nSource: SUBAGENTS.md at the workspace root (the project's instructions for " +
            "subagents, in place of AGENTS.md).\n" + authority + "member rules\n[/Harness project instructions]", frame.Content);
        // Same bound as AGENTS.md.
        await File.WriteAllTextAsync(Path.Combine(_root, "SUBAGENTS.md"), new string('m', ProjectInstructions.MaximumContentBytes + 10));
        var cut = await Member();
        Assert.Equal((ProjectInstructions.MaximumContentBytes, 10L), (cut!.Content!.Length, cut.OmittedBytes));
        // Removing every file reads as for a root.
        Assert.Equal("[Harness project instructions updated]\nNo AGENTS.md or CLAUDE.md exists at the workspace root any more; the " +
            "project instructions delivered earlier in this context no longer apply.\n[/Harness project instructions]",
            ProjectInstructions.NextRootFrame(frame.SourceSha256, null)!.Content);

        // A SUBAGENTS.md that cannot be delivered is reported, never replaced by AGENTS.md: a symbolic link, or a directory.
        var outside = Path.Combine(Path.GetTempPath(), "harness-subagents-outside-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(outside, "outside text\n");
        try
        {
            File.Delete(Path.Combine(_root, "SUBAGENTS.md"));
            File.CreateSymbolicLink(Path.Combine(_root, "SUBAGENTS.md"), outside);
            var linked = await Member();
            Assert.Equal(("SUBAGENTS.md", (string?)null), (linked!.Path, linked.Content));
            Assert.StartsWith("it is a symbolic link", linked.Problem, StringComparison.Ordinal);
            var unavailable = ProjectInstructions.NextRootFrame(null, linked)!.Content;
            Assert.StartsWith("[Harness project instructions unavailable]\nSUBAGENTS.md at the workspace root was not delivered: it is a " +
                "symbolic link", unavailable, StringComparison.Ordinal);
            Assert.DoesNotContain("agents rules", unavailable, StringComparison.Ordinal);
            Assert.DoesNotContain("outside text", unavailable, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(Path.Combine(_root, "SUBAGENTS.md"));
            File.Delete(outside);
        }
        Directory.CreateDirectory(Path.Combine(_root, "SUBAGENTS.md"));
        var directory = await Member();
        Assert.Equal("SUBAGENTS.md", directory!.Path);
        Assert.NotNull(directory.Problem);
        Assert.Equal("AGENTS.md", (await ReadRootAsync())!.Path);

        // Nested directories follow the same order.
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "AGENTS.md"), "nested agents\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "SUBAGENTS.md"), "nested member\n");
        Assert.Equal(Path.Join("sub", "SUBAGENTS.md"), (await Member("sub"))!.Path);
        Assert.Equal(Path.Join("sub", "AGENTS.md"), (await ProjectInstructions.ReadAsync(_root, "sub", CancellationToken.None))!.Path);
    }

    // The nested-result notes byte for byte: the member's names SUBAGENTS.md and is used only when one is delivered.
    [Fact]
    public void TheNestedNotesArePinned()
    {
        const string rest = " files in directories above this path, delivered once per context. Each applies to work under its applies_to " +
            "directory and refines the workspace root's project instructions; the agent's system prompt and Harness rules take precedence " +
            "where they conflict. omitted_bytes counts text beyond the delivered bound; file_read reads it.";
        Assert.Equal("The user's project instructions from AGENTS.md (or CLAUDE.md)" + rest, ProjectInstructions.NestedNote);
        Assert.Equal("The user's project instructions from SUBAGENTS.md (or else AGENTS.md or CLAUDE.md)" + rest,
            ProjectInstructions.MemberNestedNote);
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

        Assert.Equal(["src"], Owned("src/node_modules/pkg/lib/x.js"));
        Assert.Empty(Owned("vendor/dep/x.c"));
        Assert.Equal(["keep"], Owned("keep/inner/x.txt"));
        Assert.Equal(["keep"], Owned("keep/x.txt"));

        IReadOnlyList<string> Owned(string path) => ProjectInstructions.ProjectOwnedDirectories(
            _root, ProjectInstructions.NestedDirectories(_root, path, false), CancellationToken.None);
    }

    [Fact]
    public void SubmodulesAndNestedRepositoriesAreNotTheUsersProject()
    {
        // A submodule checkout has a .git file; a nested clone has a .git directory.
        Directory.CreateDirectory(Path.Combine(_root, "third_party", "lib", "src"));
        File.WriteAllText(Path.Combine(_root, "third_party", "lib", ".git"), "gitdir: ../../.git/modules/lib\n");
        Directory.CreateDirectory(Path.Combine(_root, "tools", "clone", ".git"));
        Directory.CreateDirectory(Path.Combine(_root, "tools", "clone", "x"));

        Assert.Equal(["third_party"], Owned("third_party/lib/src/a.c"));
        Assert.Equal(["tools"], Owned("tools/clone/x/a.c"));
        Assert.Equal(["third_party"], Owned("third_party/b.c"));

        IReadOnlyList<string> Owned(string path) => ProjectInstructions.ProjectOwnedDirectories(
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
