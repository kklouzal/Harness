using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Opacity measurement for shell deny rules (GAP-REPORT §5.1): every corpus command must
// be fully analysed unless the corpus names the genuinely dynamic construct it contains.
// The corpus provenance is described in Fixtures/shell-command-corpus.json.
public sealed class ShellCommandCorpusTests
{
    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Harness.slnx"))) return directory.FullName;
        throw new InvalidOperationException("The repository root was not found above the test output directory.");
    }

    private sealed record CorpusEntry(string Command, string Source, string? ExpectOpaque);

    private static (List<CorpusEntry> Entries, Dictionary<string, string> Workspace) LoadCorpus()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepositoryRoot(),
            "tests", "Harness.Server.Tests", "Fixtures", "shell-command-corpus.json")));
        var workspace = document.RootElement.GetProperty("workspace").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString()!);
        var entries = document.RootElement.GetProperty("commands").EnumerateArray().Select(entry => new CorpusEntry(
            entry.GetProperty("command").GetString()!, entry.GetProperty("source").GetString()!,
            entry.GetProperty("expectOpaque").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("expectOpaque").GetString())).ToList();
        // The Rust installer runs from /tmp, which agents can write and Harness cannot inspect.
        foreach (var run in DockerfileRunInstructions(Path.Combine(RepositoryRoot(), "src", "Harness.Server", "Dockerfile")))
            entries.Add(new(run, "src/Harness.Server/Dockerfile RUN",
                run.Contains("/tmp/rust/install.sh", StringComparison.Ordinal) ? "script run by path outside the workspace" : null));
        return (entries, workspace);
    }

    /// <summary>Each RUN instruction's shell text, with continuations joined and BuildKit flags removed.</summary>
    private static IEnumerable<string> DockerfileRunInstructions(string path)
    {
        var current = new StringBuilder();
        var inRun = false;
        foreach (var line in File.ReadLines(path))
        {
            if (!inRun)
            {
                if (!line.StartsWith("RUN ", StringComparison.Ordinal)) continue;
                inRun = true;
                current.Clear();
                var text = line[4..];
                while (text.StartsWith("--", StringComparison.Ordinal)) text = text[(text.IndexOf(' ') + 1)..];
                current.Append(text);
            }
            else current.Append('\n').Append(line);
            if (current.ToString().EndsWith('\\')) continue;
            inRun = false;
            yield return current.ToString();
        }
    }

    [Fact]
    public void CorpusCommandsAreOpaqueOnlyForGenuinelyDynamicExecution()
    {
        var (entries, workspace) = LoadCorpus();
        var analyzer = new BashCommandAnalyzer(BashParserTests.Native, null, new MemoryScriptReader(workspace), BashCommandAnalysisTests.Root);
        var unexpected = new List<string>();
        var opaque = 0;
        var commands = 0;
        foreach (var entry in entries)
        {
            var analysis = analyzer.Analyze(entry.Command);
            commands += analysis.Commands.Count;
            if (analysis.Opaque.Count > 0) opaque++;
            var constructs = analysis.Opaque.Select(item => item.Construct).ToArray();
            var expected = entry.ExpectOpaque is null ? [] : new[] { entry.ExpectOpaque };
            if (!constructs.SequenceEqual(expected))
                unexpected.Add($"{entry.Source}: '{entry.Command}' → [{string.Join(", ", constructs)}]");
        }
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Corpus: {entries.Count} command lines, {commands} simple commands, {opaque} opaque ({100.0 * opaque / entries.Count:F1}%).");
        if (unexpected.Count > 0) Assert.Fail(string.Join('\n', unexpected));
        Assert.True(entries.Count >= 150);
    }

    // Real repository scripts. Computed command names ("$compiler", "$dir/tool", "$@" in
    // wrapper functions) are opaque by design (GAP-REPORT §5.1); tree-sitter-bash 0.25.1
    // cannot parse POSIX 'for name do' without 'in'.
    [Theory]
    [InlineData("scripts/build-bash-parser", 7, "command name computed at run time")]
    [InlineData("scripts/fetch-pinned-archive", 0, null)]
    [InlineData("scripts/record-container-packages", 1, "syntax error")]
    [InlineData("scripts/test-exec-launcher", 7, "command name computed at run time")]
    [InlineData("scripts/test-with-kubernetes-test-postgres", 1, "command name computed at run time")]
    [InlineData("scripts/with-kubernetes-test-postgres", 1, "command name computed at run time")]
    public void RepositoryScriptsAreOpaqueOnlyForComputedCommandNames(string script, int opaque, string? construct)
    {
        var root = RepositoryRoot();
        var analyzer = new BashCommandAnalyzer(BashParserTests.Native, null, new WorkspaceShellScriptReader(root),
            new ShellPathRoot("/workspaces/repository", root));
        var analysis = analyzer.Analyze($"bash {script}");
        TestContext.Current.TestOutputHelper?.WriteLine($"{script}: {analysis.Commands.Count} commands, {analysis.Opaque.Count} opaque");
        Assert.Equal(opaque, analysis.Opaque.Count);
        Assert.All(analysis.Opaque, item => Assert.Equal(construct, item.Construct));
        if (opaque == 0) Assert.True(analysis.Commands.Count > 10);
    }
}
