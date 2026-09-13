using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SearchReadBoundaryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(81921)]
    public async Task ASourceThatGrowsPastTheAllowanceReadsOnlyOneSentinelByte(int maximum)
    {
        using var source = new UnderreportedStream(new byte[maximum + 100]);
        await Assert.ThrowsAnyAsync<IOException>(() => FileTools.ReadSearchTextAsync(
            source, maximum, TestContext.Current.CancellationToken));
        Assert.Equal((long)maximum + 1, source.Position);
        Assert.True(source.CanRead); // caller owns source lifetime
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(81920)]
    public async Task ExactBoundIsNotMisreportedAsTruncation(int maximum)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', maximum)));
        Assert.Equal(new string('a', maximum), await FileTools.ReadSearchTextAsync(
            source, maximum, TestContext.Current.CancellationToken));
        Assert.Equal(maximum, source.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteUnicodeAndOptionalBomKeepTheExistingTextContract(bool bom)
    {
        const string text = "café 中文 😀\nlast line";
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bom) bytes = [0xef, 0xbb, 0xbf, .. bytes];
        using var source = new MemoryStream(bytes);
        Assert.Equal(text, await FileTools.ReadSearchTextAsync(source, bytes.Length, TestContext.Current.CancellationToken));
        Assert.True(source.CanRead);
    }

    [Fact]
    public async Task CancellationAndInvalidTextDoNotFabricateACompleteResult()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var source = new MemoryStream(new byte[] { 0xff });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileTools.ReadSearchTextAsync(source, 1, cancelled.Token));
        Assert.Equal(0, source.Position);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => FileTools.ReadSearchTextAsync(source, 1, TestContext.Current.CancellationToken));
        Assert.Equal(1, source.Position); // caller can charge invalid input to the shared scan allowance
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(FileTools.MaxSearchFileBytes + 1)]
    public async Task CallerCannotAccidentallyRaiseTheEstablishedPerFileLimit(int limit)
    {
        using var source = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FileTools.ReadSearchTextAsync(source, limit, TestContext.Current.CancellationToken));
        Assert.Equal(0, source.Position);
    }

    // Models an already opened file whose actual readable bytes grew after the
    // length used for admission/capacity was observed. Reads remain real bytes.
    private sealed class UnderreportedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override long Length => 0;
    }
}
