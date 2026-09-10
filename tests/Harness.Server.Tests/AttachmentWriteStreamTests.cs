using Xunit;

namespace Harness.Server.Tests;

public sealed class AttachmentWriteStreamTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncAndAsyncWritesShareTheSameQuotaAndLeaveTheBufferOwnedByCaller(bool channel)
    {
        using var buffer = new MemoryStream();
        var attempts = 0;
        Exception Limit()
        {
            attempts++; return channel
            ? new ChannelAttachmentLimitException("channel limit")
            : new ProviderProtocolException("audio limit");
        }
        var stream = new AttachmentWriteStream(buffer, 4, Limit);
        stream.Write([9, 1, 2, 9], 1, 2);
        await stream.WriteAsync(new byte[] { 3, 4 }.AsMemory(), TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, buffer.ToArray());
        Assert.Equal(4, stream.Length);
        Assert.Equal(4, stream.Position);
        Assert.Equal(0, attempts);
        var error = await Record.ExceptionAsync(async () =>
            await stream.WriteAsync(new byte[] { 5 }.AsMemory(), TestContext.Current.CancellationToken));
        Assert.NotNull(error);
        if (channel) Assert.IsType<ChannelAttachmentLimitException>(error);
        else Assert.IsType<ProviderProtocolException>(error);
        Assert.Equal(1, attempts);
        Assert.Equal(4, stream.Length);
        stream.Write([], 0, 0); // the exact boundary still permits an empty write
        await stream.FlushAsync(TestContext.Current.CancellationToken);
        stream.Dispose();
        await stream.DisposeAsync();
        Assert.True(buffer.CanWrite);
        buffer.WriteByte(6);
        Assert.Equal(5, buffer.Length);
    }

    [Fact]
    public void LimitFailureOccursBeforeForwardingOrChangingTheAccountedLength()
    {
        using var buffer = new MemoryStream();
        using var stream = new AttachmentWriteStream(buffer, 2, () => new IOException("limit"));
        stream.Write([1], 0, 1);
        Assert.Throws<IOException>(() => stream.Write([2, 3], 0, 2));
        Assert.Equal(1, stream.Length);
        Assert.Equal(new byte[] { 1 }, buffer.ToArray());
    }

    [Fact]
    public void ZeroQuotaIsNotUnlimited()
    {
        using var buffer = new MemoryStream();
        using var stream = new AttachmentWriteStream(buffer, 0, () => new IOException("limit"));
        stream.Write([], 0, 0);
        Assert.Throws<IOException>(() => stream.Write([1], 0, 1));
        Assert.Empty(buffer.ToArray());
    }

    [Fact]
    public async Task FailedOrCancelledWritesDoNotRefundReservedQuota()
    {
        using var buffer = new FailingBuffer();
        using var stream = new AttachmentWriteStream(buffer, 2, () => new InvalidOperationException("limit"));
        Assert.Throws<IOException>(() => stream.Write([1], 0, 1));
        Assert.Equal(1, stream.Length);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await stream.WriteAsync(new byte[] { 2 }.AsMemory(), cancellation.Token));
        Assert.Equal(2, stream.Length);
        Assert.Throws<InvalidOperationException>(() => stream.Write([3], 0, 1));
        Assert.Empty(buffer.ToArray());
    }

    [Fact]
    public void WrapperDoesNotExposeReadOrSeekOperations()
    {
        using var buffer = new MemoryStream();
        using var stream = new AttachmentWriteStream(buffer, 4, () => new IOException("limit"));
        Assert.False(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.True(stream.CanWrite);
        Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
        Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(0));
        Assert.Throws<NotSupportedException>(() => stream.Position = 0);
    }

    private sealed class FailingBuffer : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("write failed");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromCanceled(cancellationToken);
    }
}
