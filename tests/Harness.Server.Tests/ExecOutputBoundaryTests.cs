using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecOutputBoundaryTests : IDisposable
{
    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "harness-output-boundaries", Guid.NewGuid().ToString("N"));

    public ExecOutputBoundaryTests() => Directory.CreateDirectory(_workspace);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommandNulIsRejectedBeforePersistence(bool background)
    {
        var json = JsonSerializer.Serialize(new { command = "printf before\0after", background });
        Assert.False(ExecTool.TryParseArguments(json, out var command, out var error));
        Assert.Null(command);
        Assert.True(TextBounds.IsPersistable(error));
        Assert.Contains("NUL", error, StringComparison.Ordinal);
        Assert.False(ExecTool.IsValidRuntimeCommand("printf before\0after"));
        Assert.Throws<ArgumentException>(() =>
            ExecTool.WithConversationBrowserSession("printf before\0after", Guid.NewGuid()));
    }

    [Fact]
    public void InteractiveCommandNulIsRejectedButExactTerminalInputRemainsSupported()
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(
            "{\"action\":\"start\",\"command\":\"echo\\u0000x\"}", out var invalid, out var error));
        Assert.Null(invalid);
        Assert.True(TextBounds.IsPersistable(error));
        Assert.True(ExecInteractiveTool.TryParseArguments(
            "{\"action\":\"interact\",\"input\":\"a\\u0000b\",\"raw\":true}", out var input, out error));
        Assert.Null(error);
        Assert.Equal("a\0b", input!.Input);
        Assert.True(ExecInteractiveTool.TryParseArguments(
            "{\"action\":\"interact\",\"input_hex\":\"00\"}", out var bytes, out error));
        Assert.Null(error);
        Assert.Equal("00", bytes!.InputHex);
    }

    [Fact]
    public async Task SmallBinaryOutputIsPersistableOnBothStreamsWithoutFalseTruncation()
    {
        var raw = new byte[] { (byte)'a', 0, 0xFF, (byte)'b', 0xF0, 0x9F, 0x98, 0x80 };
        await File.WriteAllBytesAsync(Path.Combine(_workspace, "small.bin"), raw);
        var result = await ExecTool.ExecuteAsync("cat small.bin; cat small.bin >&2", _workspace);
        Assert.Equal("succeeded", result.Status);
        Assert.Equal("a\uFFFD\uFFFDb😀", result.Stdout);
        Assert.Equal(result.Stdout, result.Stderr);
        Assert.True(TextBounds.IsPersistable(result.Stdout));
        Assert.True(TextBounds.IsPersistable(result.Stderr));
        Assert.Equal(raw.Length, result.StdoutByteCount);
        Assert.Equal(raw.Length, result.StderrByteCount);
        Assert.False(result.StdoutTruncated);
        Assert.False(result.StderrTruncated);
        Assert.False(result.StdoutSpilled);
        Assert.False(result.StderrSpilled);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public async Task ReplacementExpansionSpillsExactBytesEvenBelowRawThreshold(int repeated)
    {
        var raw = Enumerable.Repeat((byte)repeated, 30_000).Append((byte)'z').ToArray();
        Assert.True(raw.Length < ExecTool.MaxOutputBytes);
        await File.WriteAllBytesAsync(Path.Combine(_workspace, "expanded.bin"), raw);
        var result = await ExecTool.ExecuteAsync("cat expanded.bin; cat expanded.bin >&2", _workspace);
        Assert.Equal("succeeded", result.Status);
        Assert.Equal(raw.Length, result.StdoutByteCount);
        Assert.Equal(raw.Length, result.StderrByteCount);
        Assert.True(result.StdoutTruncated);
        Assert.True(result.StderrTruncated);
        Assert.True(result.StdoutSpilled);
        Assert.True(result.StderrSpilled);
        Assert.Null(result.StdoutSpillError);
        Assert.Null(result.StderrSpillError);
        Assert.True(TextBounds.IsPersistable(result.Stdout));
        Assert.True(TextBounds.IsPersistable(result.Stderr));
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stderr) <= ExecTool.MaxOutputBytes);
        Assert.Equal(raw, await File.ReadAllBytesAsync(Path.Combine(_workspace, result.StdoutSpillPath!)));
        Assert.Equal(raw, await File.ReadAllBytesAsync(Path.Combine(_workspace, result.StderrSpillPath!)));
    }

    [Fact]
    public async Task ExpansionSpillFailureIsReportedWithoutPretendingThePreviewIsComplete()
    {
        var id = Guid.NewGuid();
        var raw = Enumerable.Repeat((byte)0xFF, 30_000).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_workspace, "expanded.bin"), raw);
        Directory.CreateDirectory(Path.Combine(_workspace, ".harness", "exec-output", id.ToString("N"), "stdout.log"));
        var result = await ExecTool.ExecuteAsync("cat expanded.bin", _workspace, executionId: id);
        Assert.Equal("succeeded", result.Status);
        Assert.True(result.StdoutTruncated);
        Assert.False(result.StdoutSpilled);
        Assert.Null(result.StdoutSpillPath);
        Assert.NotNull(result.StdoutSpillError);
        Assert.Contains("full output was not preserved", result.Stdout, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(result.Stdout) <= ExecTool.MaxOutputBytes);
        Assert.Equal(raw.Length, result.StdoutByteCount);
    }

    [Fact]
    public async Task CompleteTrailingInvalidSequenceIsRepresentedWithoutInventingTruncation()
    {
        await File.WriteAllBytesAsync(Path.Combine(_workspace, "tail.bin"), [(byte)'x', 0xF0, 0x9F]);
        var result = await ExecTool.ExecuteAsync("cat tail.bin", _workspace);
        Assert.Equal("x\uFFFD", result.Stdout);
        Assert.Equal(3, result.StdoutByteCount);
        Assert.False(result.StdoutTruncated);
        Assert.False(result.StdoutSpilled);
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
