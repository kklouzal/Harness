using System.Security.Cryptography;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ManagedAttachmentRetirementHashTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16385)]
    public async Task ExactBytesMatchTheWholeInputOracleWithOneEofWitness(int count)
    {
        var bytes = Enumerable.Range(0, count).Select(value => (byte)(value % 256)).ToArray();
        using var stream = new CountedStream(bytes);
        Assert.True(await ManagedAttachmentRetirements.MatchesSavedBytesAsync(stream, count,
            SHA256.HashData(bytes), TestContext.Current.CancellationToken));
        Assert.Equal(count, stream.BytesRead);
        Assert.InRange(stream.MaxRequested, 1, Math.Max(1, Math.Min(16384, count)));
        Assert.True(stream.CanRead); // Ownership remains with the caller.
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task ShortOrExtraInputIsNotSilentlyClipped(int actual)
    {
        using var stream = new CountedStream(new byte[actual]);
        Assert.False(await ManagedAttachmentRetirements.MatchesSavedBytesAsync(stream, 7,
            SHA256.HashData(new byte[7]), TestContext.Current.CancellationToken));
        Assert.InRange(stream.BytesRead, 0, 8);
    }

    [Fact]
    public void TheCleanupDeadlineLeavesTimeToReadTheLargestCopy()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), ManagedAttachmentRetirements.CleanupDeadline(1_000));
        // 256 MiB from a share on a 100 Mbit/s link (at most 12.5 MB/s) takes over 21 seconds.
        Assert.InRange(ManagedAttachmentRetirements.CleanupDeadline(AttachmentLimits.MediaCeilingBytes),
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task AContinuouslyGrowingSourceCannotExceedExpectedPlusOneBytes()
    {
        using var stream = new CountedStream(new byte[7], growsForever: true);
        Assert.False(await ManagedAttachmentRetirements.MatchesSavedBytesAsync(stream, 7,
            SHA256.HashData(new byte[7]), TestContext.Current.CancellationToken));
        Assert.Equal(8, stream.BytesRead);
        Assert.Equal(2, stream.Reads);
    }

    [Fact]
    public async Task CancelledOrInvalidProofNeverReadsOrDisposesTheCallerStream()
    {
        using var stream = new CountedStream([]);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagedAttachmentRetirements.MatchesSavedBytesAsync(
            stream, 0, SHA256.HashData(Array.Empty<byte>()), cancellation.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => ManagedAttachmentRetirements.MatchesSavedBytesAsync(
            stream, AttachmentLimits.MediaCeilingBytes + 1, SHA256.HashData(Array.Empty<byte>()), CancellationToken.None));
        Assert.Equal(0, stream.Reads);
        Assert.True(stream.CanRead);
    }

    private sealed class CountedStream(byte[] bytes, bool growsForever = false) : Stream
    {
        private int position;
        private bool disposed;
        internal int BytesRead;
        internal int Reads;
        internal int MaxRequested;
        public override bool CanRead => !disposed;
        public override bool CanSeek => growsForever; // Initial length looks valid, then grows during reads.
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Reads++; MaxRequested = Math.Max(MaxRequested, buffer.Length);
            var count = growsForever ? buffer.Length : Math.Min(buffer.Length, bytes.Length - position);
            if (growsForever) buffer.Span[..count].Clear();
            else bytes.AsSpan(position, count).CopyTo(buffer.Span);
            position += count; BytesRead += count;
            return ValueTask.FromResult(count);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { disposed = true; base.Dispose(disposing); }
    }
}
