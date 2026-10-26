using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// The native shim (libharness_bash.so) is built by scripts/build-bash-parser during the
// server build and copied beside the tests; these tests use the real library.
public sealed class BashParserTests
{
    internal static readonly BashParserLibrary Library = BashParserLibrary.FromApplicationDirectory();

    internal static NativeBashParser Native => (NativeBashParser)(Library.Parser
        ?? throw new InvalidOperationException("The native Bash parser must be built for these tests: " + Library.Diagnostic));

    [Fact]
    public void ParsesACompleteTreeWithFieldsAndRanges()
    {
        var source = Encoding.UTF8.GetBytes("FOO=1 git push -f \"o$x\" > out.txt && echo ok");
        var outcome = Native.Parse(source);
        Assert.Equal(BashParseStatus.Ok, outcome.Status);
        var tree = outcome.Tree!;
        Assert.Equal("program", tree.Kind(tree.Root));
        Assert.Equal(-1, tree.Parent(tree.Root));
        Assert.False(tree.HasSyntaxError(out _));
        var commands = Enumerable.Range(0, tree.Count).Where(node => tree.Kind(node) == "command").ToArray();
        Assert.Equal(2, commands.Length);
        var name = tree.ChildByField(commands[0], "name")!.Value;
        Assert.Equal("git", tree.Text(name));
        var redirect = Enumerable.Range(0, tree.Count).Single(node => tree.Kind(node) == "file_redirect");
        Assert.Equal("out.txt", tree.Text(tree.ChildByField(redirect, "destination")!.Value));
        // Ranges are UTF-8 byte offsets into the source.
        Assert.All(Enumerable.Range(0, tree.Count), node => Assert.InRange(tree.EndByte(node), tree.StartByte(node), source.Length));
    }

    [Fact]
    public void MalformedInputYieldsErrorNodesNotFailures()
    {
        foreach (var text in new[] { "echo \"unterminated", "if true; then", "a | | b", "exec 3<> f", "$(", "\0\u0001ÿ" })
        {
            var outcome = Native.Parse(Encoding.UTF8.GetBytes(text));
            Assert.Equal(BashParseStatus.Ok, outcome.Status);
            Assert.True(outcome.Tree!.HasSyntaxError(out var node), text);
            Assert.InRange(node, 0, outcome.Tree.Count - 1);
        }
        var invalidUtf8 = Native.Parse([0x65, 0x63, 0x68, 0x6f, 0x20, 0xff, 0xfe, 0x0a]);
        Assert.Equal(BashParseStatus.Ok, invalidUtf8.Status);
    }

    [Fact]
    public void EmptyInputParsesToAnEmptyProgram()
    {
        var outcome = Native.Parse([]);
        Assert.Equal(BashParseStatus.Ok, outcome.Status);
        Assert.Equal("program", outcome.Tree!.Kind(0));
    }

    [Fact]
    public void InputAndNodeBoundsAreEnforced()
    {
        Assert.Equal(BashParseStatus.SourceTooLarge,
            Native.Parse(new byte[NativeBashParser.MaxSourceBytes + 1]).Status);
        var many = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("echo a; ", 100)));
        Assert.Equal(BashParseStatus.NodeLimit, Native.Parse(many, NativeBashParser.ParseTimeout, 10).Status);
        Assert.Equal(BashParseStatus.Ok, Native.Parse(many, NativeBashParser.ParseTimeout, 100_000).Status);
    }

    [Fact]
    public void ParseTimeoutCancelsLongParses()
    {
        var large = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("if a; then b \"$(c | d)\" > e; fi\n", 20_000)));
        Assert.True(large.Length < NativeBashParser.MaxSourceBytes);
        Assert.Equal(BashParseStatus.TimedOut, Native.Parse(large, TimeSpan.FromMicroseconds(1), NativeBashParser.MaxNodes).Status);
        // The same parser stays usable after a cancelled parse.
        Assert.Equal(BashParseStatus.Ok, Native.Parse(Encoding.UTF8.GetBytes("echo ok")).Status);
    }

    [Fact]
    public void ConcurrentParsesShareNoState()
    {
        var results = new string[64];
        Parallel.For(0, results.Length, index =>
        {
            var tree = Native.Parse(Encoding.UTF8.GetBytes($"cmd{index} arg{index} | other{index}")).Tree!;
            results[index] = string.Join(',', Enumerable.Range(0, tree.Count)
                .Where(node => tree.Kind(node) == "command_name").Select(tree.Text));
        });
        for (var index = 0; index < results.Length; index++)
            Assert.Equal($"cmd{index},other{index}", results[index]);
    }

    [Fact]
    public void MissingOrIncompatibleLibrariesAreReportedNotLoaded()
    {
        using var missing = new BashParserLibrary(Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}", BashParserLibrary.FileName));
        Assert.Null(missing.Parser);
        Assert.Contains("could not be loaded", missing.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("build-bash-parser", missing.Diagnostic, StringComparison.Ordinal);

        // A loadable library without the shim's exports is refused, not half-used.
        using var foreign = new BashParserLibrary("libc.so.6");
        Assert.Null(foreign.Parser);
        Assert.Contains("incomplete", foreign.Diagnostic, StringComparison.Ordinal);
    }
}
