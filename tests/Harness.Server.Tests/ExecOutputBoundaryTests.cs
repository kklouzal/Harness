using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    [Theory]
    [InlineData(ExecTool.MinOutputBytes)]
    [InlineData(4_000)]
    public async Task ASmallerOutputBoundKeepsTheEndAndTheWholeFile(int bound)
    {
        var result = await ExecTool.ExecuteAsync("seq 1 5000; seq 1 100 >&2", _workspace, maximumOutputBytes: bound);
        var full = string.Concat(Enumerable.Range(1, 5000).Select(number => $"{number}\n"));
        Assert.True(result.StdoutTruncated && result.StdoutSpilled);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.Stdout), bound / 2, bound);
        Assert.StartsWith("1\n2\n", result.Stdout, StringComparison.Ordinal);
        Assert.EndsWith("4999\n5000\n", result.Stdout, StringComparison.Ordinal);
        Assert.Contains($"[HARNESS_SPILL path={result.StdoutSpillPath} offset=0 total_bytes={full.Length}]", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(full, await File.ReadAllTextAsync(Path.Combine(_workspace, result.StdoutSpillPath!)));
        // What fits is returned as it is, and leaves no file.
        Assert.Equal(string.Concat(Enumerable.Range(1, 100).Select(number => $"{number}\n")), result.Stderr);
        Assert.False(result.StderrTruncated || result.StderrSpilled);
    }

    [Theory]
    [InlineData("""{"command":"true","max_output_bytes":1023}""", "from 1024 to 65536")]
    [InlineData("""{"command":"true","max_output_bytes":65537}""", "from 1024 to 65536")]
    [InlineData("""{"command":"true","max_output_bytes":"2048"}""", "from 1024 to 65536")]
    [InlineData("""{"command":"true","background":true,"max_output_bytes":2048}""", "'max_output_bytes' is for foreground commands. A background job's output is read with exec_status, whose tail_bytes or max_output_tokens bounds it")]
    [InlineData("""{"command":"true","max_output_tokens":255}""", "'max_output_tokens' must be a whole number from 256 to 16384, about 4 bytes each")]
    [InlineData("""{"command":"true","max_output_tokens":16385}""", "from 256 to 16384")]
    [InlineData("""{"command":"true","max_output_tokens":512.5}""", "from 256 to 16384")]
    [InlineData("""{"command":"true","max_output_tokens":512,"max_output_tokens":512}""", "duplicate property 'max_output_tokens'")]
    [InlineData("""{"command":"true","background":true,"max_output_tokens":512}""", "'max_output_tokens' is for foreground commands")]
    public void AnOutputBoundThatCannotApplyIsRejected(string json, string expected)
    {
        Assert.False(ExecTool.TryParseArguments(json, out _, out _, out _, out _, out _, out _, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    // A token counts as four bytes; given both, the smaller limit holds, in either order.
    [Theory]
    [InlineData("""{"command":"true"}""", null)]
    [InlineData("""{"command":"true","max_output_tokens":256}""", 1_024)]
    [InlineData("""{"command":"true","max_output_tokens":16384}""", ExecTool.MaxOutputBytes)]
    [InlineData("""{"command":"true","max_output_tokens":500,"max_output_bytes":4000}""", 2_000)]
    [InlineData("""{"command":"true","max_output_bytes":1500,"max_output_tokens":500}""", 1_500)]
    public void ALimitInTokensIsALimitInBytes(string json, int? expected)
    {
        Assert.True(ExecTool.TryParseArguments(json, out _, out _, out _, out _, out _, out var bytes, out _, out var error), error);
        Assert.Equal(expected, bytes);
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

    // Head + omitted-middle marker + tail. The marker states the exact omitted byte
    // range, its line breaks and the spill path; the head and tail are exact UTF-8
    // sub-ranges of the captured bytes, so head + omitted + tail reconstructs them.
    private static readonly Regex Omission = new(
        @"\n\[\.\.\. (?<omitted>\d+) bytes \((?<lines>\d+) line breaks\) omitted from byte offset (?<from>\d+) of (?<total>\d+); " +
        @"(?:full output saved at (?<path>\S+) \.\.\.\]\n\[HARNESS_SPILL path=\k<path> offset=0 total_bytes=\k<total>\]|full output was not preserved \.\.\.\])\n",
        RegexOptions.CultureInvariant);

    private async Task<ExecTool.StreamResult> CaptureAsync(byte[] raw, string name = "stdout.log", int chunk = 0)
    {
        using var capture = new ExecTool.BoundedUtf8Capture(
            ExecTool.MaxOutputBytes, _workspace, $".harness/exec-output/{Guid.NewGuid():N}", name);
        using var source = chunk == 0 ? (Stream)new MemoryStream(raw) : new ChunkedStream(raw, chunk);
        await capture.CopyFromAsync(source);
        return capture.GetResult();
    }

    private static (string Head, Match Marker, string Tail) SplitPreview(string preview)
    {
        var marker = Omission.Match(preview);
        Assert.True(marker.Success, "The truncated preview must contain one omission marker.");
        Assert.Single(Omission.Matches(preview));
        return (preview[..marker.Index], marker, preview[(marker.Index + marker.Length)..]);
    }

    private static void AssertExactReconstruction(byte[] raw, ExecTool.StreamResult result)
    {
        Assert.True(result.Truncated);
        Assert.True(Encoding.UTF8.GetByteCount(result.Preview) <= ExecTool.MaxOutputBytes);
        var (head, marker, tail) = SplitPreview(result.Preview);
        var from = int.Parse(marker.Groups["from"].Value);
        var omitted = int.Parse(marker.Groups["omitted"].Value);
        Assert.Equal(raw.Length, long.Parse(marker.Groups["total"].Value));
        Assert.Equal(Encoding.UTF8.GetBytes(head), raw[..from]);
        Assert.Equal(Encoding.UTF8.GetBytes(tail), raw[(from + omitted)..]);
        Assert.Equal(raw.AsSpan(from, omitted).Count((byte)'\n'), int.Parse(marker.Groups["lines"].Value));
    }

    [Fact]
    public async Task OverflowPreviewKeepsHeadAndTailWithExactOmittedMiddleAndSpillReference()
    {
        var text = new StringBuilder();
        for (var line = 0; text.Length <= 3 * ExecTool.MaxOutputBytes; line++)
            text.Append("line ").Append(line.ToString("D6")).Append('\n');
        text.Append("error CS1002: ; expected\nBuild FAILED.\n");
        var raw = Encoding.UTF8.GetBytes(text.ToString());

        var result = await CaptureAsync(raw, chunk: 5_003);

        AssertExactReconstruction(raw, result);
        Assert.True(result.Spilled);
        Assert.Null(result.SpillError);
        var (head, marker, tail) = SplitPreview(result.Preview);
        Assert.Equal(result.SpillPath, marker.Groups["path"].Value);
        Assert.Contains($"[HARNESS_SPILL path={result.SpillPath} offset=0 total_bytes={raw.Length}]",
            result.Preview, StringComparison.Ordinal);
        Assert.StartsWith("line 000000\n", head, StringComparison.Ordinal);
        Assert.EndsWith("error CS1002: ; expected\nBuild FAILED.\n", tail, StringComparison.Ordinal);
        // Three quarters of the text budget go to the tail, where summaries usually are.
        var headBytes = Encoding.UTF8.GetByteCount(head);
        var tailBytes = Encoding.UTF8.GetByteCount(tail);
        Assert.InRange(headBytes, ExecTool.MaxOutputBytes / 4 - 512, ExecTool.MaxOutputBytes / 4);
        Assert.InRange(tailBytes, 3 * (ExecTool.MaxOutputBytes / 4) - 512, 3 * (ExecTool.MaxOutputBytes / 4));
        Assert.True(Encoding.UTF8.GetByteCount(result.Preview) > ExecTool.MaxOutputBytes - 16);
        Assert.Equal(raw, await File.ReadAllBytesAsync(Path.Combine(_workspace, result.SpillPath!)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(ExecTool.MaxOutputBytes)]
    [InlineData(ExecTool.MaxOutputBytes + 7)]
    public async Task OverflowJustBeyondAndWellBeyondTheBudgetReconstructsExactly(int extra)
    {
        var raw = Enumerable.Range(0, ExecTool.MaxOutputBytes + extra)
            .Select(index => index % 61 == 60 ? (byte)'\n' : (byte)('a' + index % 26)).ToArray();
        var result = await CaptureAsync(raw, chunk: 8_192);
        AssertExactReconstruction(raw, result);
        Assert.True(result.Spilled);
        Assert.Equal(raw.Length, result.ByteCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HeadCutNeverSplitsAMultibyteScalar(int asciiPrefix)
    {
        // Every alignment of 3-byte scalars against the head budget is exercised.
        var raw = Enumerable.Repeat((byte)'p', asciiPrefix)
            .Concat(Enumerable.Range(0, 40_000).SelectMany(_ => "€"u8.ToArray()))
            .Concat(Enumerable.Repeat((byte)'z', 1_000)).ToArray();
        var result = await CaptureAsync(raw);
        AssertExactReconstruction(raw, result);
        var (head, _, _) = SplitPreview(result.Preview);
        Assert.DoesNotContain('\uFFFD', result.Preview);
        Assert.Equal(new string('p', asciiPrefix), head[..asciiPrefix]);
        Assert.All(head[asciiPrefix..], character => Assert.Equal('€', character));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TailCutNeverSplitsAMultibyteScalar(int asciiSuffix)
    {
        // Four-byte scalars against every tail-start alignment.
        var raw = Enumerable.Repeat((byte)'a', ExecTool.MaxOutputBytes)
            .Concat(Enumerable.Range(0, 20_000).SelectMany(_ => "😀"u8.ToArray()))
            .Concat(Enumerable.Repeat((byte)'s', asciiSuffix)).ToArray();
        var result = await CaptureAsync(raw, chunk: 4_099);
        AssertExactReconstruction(raw, result);
        var (_, _, tail) = SplitPreview(result.Preview);
        Assert.DoesNotContain('\uFFFD', result.Preview);
        Assert.EndsWith(new string('s', asciiSuffix), tail, StringComparison.Ordinal);
        Assert.Matches("^(?:😀)+s*$", tail);
    }

    [Fact]
    public async Task InvalidBytesAtBothCutsStayWithinBudgetAndCountRawBytes()
    {
        var raw = Enumerable.Range(0, 3 * ExecTool.MaxOutputBytes)
            .Select(index => index % 5 == 0 ? (byte)0xFF : index % 7 == 0 ? (byte)0 : (byte)'q').ToArray();
        var result = await CaptureAsync(raw);
        Assert.True(Encoding.UTF8.GetByteCount(result.Preview) <= ExecTool.MaxOutputBytes);
        Assert.True(TextBounds.IsPersistable(result.Preview));
        var (head, marker, tail) = SplitPreview(result.Preview);
        var from = int.Parse(marker.Groups["from"].Value);
        var omitted = int.Parse(marker.Groups["omitted"].Value);
        Assert.Contains('\uFFFD', head);
        Assert.Contains('\uFFFD', tail);
        // Each displayed scalar represents one raw byte here, so the ranges still add up.
        Assert.Equal(from, head.Length);
        Assert.Equal(raw.Length - from - omitted, tail.Length);
    }

    [Fact]
    public async Task ReplacementExpansionBelowRawThresholdUsesTheSameHeadAndTailMarker()
    {
        var raw = Enumerable.Repeat((byte)0xFF, 30_000).Append((byte)'z').ToArray();
        var result = await CaptureAsync(raw);
        Assert.True(result.Spilled);
        Assert.True(Encoding.UTF8.GetByteCount(result.Preview) <= ExecTool.MaxOutputBytes);
        var (head, marker, tail) = SplitPreview(result.Preview);
        Assert.EndsWith("\uFFFDz", tail, StringComparison.Ordinal);
        Assert.Equal(raw.Length, head.Length + int.Parse(marker.Groups["omitted"].Value) + tail.Length);
        Assert.Equal(raw, await File.ReadAllBytesAsync(Path.Combine(_workspace, result.SpillPath!)));
    }

    [Fact]
    public async Task SeparateStreamsGetTheirOwnTailsAndSpillReferences()
    {
        var result = await ExecTool.ExecuteAsync(
            "head -c 70000 /dev/zero | tr '\\0' x; echo STDOUT-END; " +
            "head -c 90000 /dev/zero | tr '\\0' y >&2; echo STDERR-END >&2",
            _workspace);
        Assert.Equal("succeeded", result.Status);
        var (stdoutHead, stdoutMarker, stdoutTail) = SplitPreview(result.Stdout);
        var (stderrHead, stderrMarker, stderrTail) = SplitPreview(result.Stderr);
        Assert.StartsWith("xxx", stdoutHead, StringComparison.Ordinal);
        Assert.EndsWith("STDOUT-END\n", stdoutTail, StringComparison.Ordinal);
        Assert.StartsWith("yyy", stderrHead, StringComparison.Ordinal);
        Assert.EndsWith("STDERR-END\n", stderrTail, StringComparison.Ordinal);
        Assert.Equal(result.StdoutSpillPath, stdoutMarker.Groups["path"].Value);
        Assert.Equal(result.StderrSpillPath, stderrMarker.Groups["path"].Value);
        Assert.EndsWith("/stdout.log", result.StdoutSpillPath, StringComparison.Ordinal);
        Assert.EndsWith("/stderr.log", result.StderrSpillPath, StringComparison.Ordinal);
        Assert.Equal("70011", stdoutMarker.Groups["total"].Value);
        Assert.Equal("90011", stderrMarker.Groups["total"].Value);
    }

    [Fact]
    public async Task UnpreservedOverflowStatesOmissionWithoutClaimingASpillPath()
    {
        var id = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(_workspace, ".harness", "exec-output", id.ToString("N"), "stdout.log"));
        var result = await ExecTool.ExecuteAsync(
            "head -c 100000 /dev/zero | tr '\\0' x; echo LAST", _workspace, executionId: id);
        Assert.False(result.StdoutSpilled);
        Assert.NotNull(result.StdoutSpillError);
        var (_, marker, tail) = SplitPreview(result.Stdout);
        Assert.False(marker.Groups["path"].Success);
        Assert.DoesNotContain("HARNESS_SPILL", result.Stdout, StringComparison.Ordinal);
        Assert.EndsWith("LAST\n", tail, StringComparison.Ordinal);
    }

    private sealed class ChunkedStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
