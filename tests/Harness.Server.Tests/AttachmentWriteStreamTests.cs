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

    [Fact]
    public void InvalidConstructorInputsDoNotTakeOwnershipOfTheDestination()
    {
        using var buffer = new MemoryStream();
        Assert.Throws<ArgumentNullException>(() => new AttachmentWriteStream(null!, 1, () => new IOException()));
        Assert.Throws<ArgumentNullException>(() => new AttachmentWriteStream(buffer, 1, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AttachmentWriteStream(buffer, -1, () => new IOException()));
        Assert.True(buffer.CanWrite);
        using var maximum = new AttachmentWriteStream(buffer, long.MaxValue, () => new IOException());
        maximum.WriteByte(1);
        Assert.Equal(1, maximum.Length);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, -1)]
    [InlineData(2, 1)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(1, int.MaxValue)]
    public async Task InvalidArrayRangesDoNotSpendTheWriteQuota(int offset, int count)
    {
        using var buffer = new MemoryStream();
        var limitCalls = 0;
        using var stream = new AttachmentWriteStream(buffer, 1, () => { limitCalls++; return new IOException("limit"); });
        Assert.ThrowsAny<ArgumentException>(() => stream.Write(new byte[2], offset, count));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await stream.WriteAsync(new byte[2], offset, count, TestContext.Current.CancellationToken));
        Assert.Equal(0, stream.Length);
        Assert.Equal(0, limitCalls);
        Assert.Empty(buffer.ToArray());
        stream.WriteByte(9);
        Assert.Equal(new byte[] { 9 }, buffer.ToArray());
    }

    [Fact]
    public async Task NullArraysDoNotSpendTheWriteQuota()
    {
        using var buffer = new MemoryStream();
        using var stream = new AttachmentWriteStream(buffer, 1, () => new IOException("limit"));
        Assert.Throws<ArgumentNullException>(() => stream.Write(null!, 0, 1));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await stream.WriteAsync(null!, 0, 1, TestContext.Current.CancellationToken));
        Assert.Equal(0, stream.Length);
        stream.WriteByte(1);
        Assert.Equal(1, buffer.Length);
    }

    [Fact]
    public async Task ArraySpanByteAndAsyncWritesForwardThroughOneAccountingPath()
    {
        using var buffer = new DirectWriter();
        using var stream = new AttachmentWriteStream(buffer, 5, () => new IOException("limit"));
        stream.Write(new byte[] { 1 }, 0, 1);
        stream.Write(new byte[] { 2 }.AsSpan());
        stream.WriteByte(3);
        await stream.WriteAsync(new byte[] { 4 }, 0, 1, TestContext.Current.CancellationToken);
        await stream.WriteAsync(new byte[] { 5 }.AsMemory(), TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, buffer.Bytes);
        Assert.Equal(1, buffer.ArrayCalls);
        Assert.Equal(2, buffer.SpanCalls);
        Assert.Equal(2, buffer.MemoryCalls);
        Assert.Equal(5, stream.Length);
        Assert.Throws<IOException>(() => stream.WriteByte(6));
        stream.Write(ReadOnlySpan<byte>.Empty);
        await stream.WriteAsync(Array.Empty<byte>(), 0, 0, TestContext.Current.CancellationToken);
        Assert.Equal(5, stream.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalEndsTheWrapperButKeepsTheBufferOpen(bool asyncFirst)
    {
        using var buffer = new MemoryStream();
        var stream = new AttachmentWriteStream(buffer, 3, () => new IOException("limit"));
        stream.WriteByte(1);
        if (asyncFirst) await stream.DisposeAsync();
        else stream.Dispose();
        stream.Dispose();
        await stream.DisposeAsync();
        Assert.False(stream.CanWrite);
        Assert.True(buffer.CanWrite);
        Assert.Throws<ObjectDisposedException>(() => { _ = stream.Length; });
        Assert.Throws<ObjectDisposedException>(() => { _ = stream.Position; });
        Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(2));
        Assert.Throws<ObjectDisposedException>(() => stream.Write(new byte[] { 2 }, 0, 1));
        Assert.Throws<ObjectDisposedException>(() => stream.Write(new byte[] { 2 }.AsSpan()));
        Assert.Throws<ObjectDisposedException>(() => stream.Flush());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await stream.FlushAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await stream.WriteAsync(new byte[] { 2 }, 0, 1, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await stream.WriteAsync(new byte[] { 2 }.AsMemory(), TestContext.Current.CancellationToken));
        Assert.Equal(new byte[] { 1 }, buffer.ToArray());
        buffer.WriteByte(3);
        Assert.Equal(new byte[] { 1, 3 }, buffer.ToArray());
    }

    [Fact]
    public async Task CancelledArrayAndMemoryAttemptsRetainTheSameReservationPolicy()
    {
        using var buffer = new MemoryStream();
        using var stream = new AttachmentWriteStream(buffer, 2, () => new IOException("limit"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await stream.WriteAsync(new byte[] { 1 }, 0, 1, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await stream.WriteAsync(new byte[] { 2 }.AsMemory(), cancelled.Token));
        Assert.Equal(2, stream.Length);
        Assert.Empty(buffer.ToArray());
        Assert.Throws<IOException>(() => stream.WriteByte(3));
    }

    [Fact]
    public void WritabilityReflectsTheCallerOwnedDestination()
    {
        using var buffer = new MemoryStream();
        using var stream = new AttachmentWriteStream(buffer, 1, () => new IOException("limit"));
        Assert.True(stream.CanWrite);
        buffer.Dispose();
        Assert.False(stream.CanWrite);
    }

    private sealed class DirectWriter : Stream
    {
        private readonly MemoryStream _buffer = new();
        internal int ArrayCalls { get; private set; }
        internal int SpanCalls { get; private set; }
        internal int MemoryCalls { get; private set; }
        internal byte[] Bytes => _buffer.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }
        public override void Flush() => _buffer.Flush();
        public override void Write(byte[] buffer, int offset, int count) { ArrayCalls++; _buffer.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { SpanCalls++; _buffer.Write(buffer); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { MemoryCalls++; return _buffer.WriteAsync(buffer, cancellationToken); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _buffer.Dispose(); base.Dispose(disposing); }
    }

    private sealed class FailingBuffer : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("write failed");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromCanceled(cancellationToken);
    }
}
