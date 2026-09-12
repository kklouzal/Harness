using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class BoundedReadStreamTests
{
    [Fact]
    public async Task MemoryArrayAndConvenienceOverloadsUseTheSameAsyncBound()
    {
        using var source = new TestSource([1, 2, 3, 4, 5]);
        await using var bounded = new BoundedReadStream(source, 5, () => new IOException("limit"), leaveOpen: true);
        var output = new byte[5];
        Assert.Equal(2, await bounded.ReadAsync(output.AsMemory(0, 2), TestContext.Current.CancellationToken));
        Assert.Equal(2, await bounded.ReadAsync(output, 2, 2, TestContext.Current.CancellationToken));
        Assert.Equal(1, await bounded.ReadAsync(output, 4, 1));
        Assert.Equal(0, await bounded.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, output);
        Assert.Equal(4, source.ReadCalls);
        Assert.Equal(5, source.ReadBytes);
    }

    [Fact]
    public async Task CopyAndJsonConsumersUseTheBoundedAsyncPath()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"value\":\"café 中文 😀\"}");
        using (var source = new TestSource(bytes))
        await using (var bounded = new BoundedReadStream(source, bytes.Length, () => new IOException("limit")))
        using (var copied = new MemoryStream())
        {
            await bounded.CopyToAsync(copied, 3, TestContext.Current.CancellationToken);
            Assert.Equal(bytes, copied.ToArray());
        }
        using (var source = new TestSource(bytes))
        await using (var bounded = new BoundedReadStream(source, bytes.Length, () => new IOException("limit")))
        using (var json = await JsonDocument.ParseAsync(bounded, cancellationToken: TestContext.Current.CancellationToken))
            Assert.Equal("café 中文 😀", json.RootElement.GetProperty("value").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneOverLimitProbeIsNeverReturnedAsSuccessOrRepeated(bool array)
    {
        using var source = new TestSource([1, 2, 3, 4, 5]);
        var failure = new IOException("actual configured limit");
        await using var bounded = new BoundedReadStream(source, 2, () => failure, leaveOpen: true);
        var buffer = new byte[4];
        Assert.Equal(2, await bounded.ReadAsync(buffer.AsMemory(0, 2), TestContext.Current.CancellationToken));
        async Task ReadMore()
        {
            if (array) await bounded.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken);
            else await bounded.ReadAsync(buffer.AsMemory(), TestContext.Current.CancellationToken);
        }
        Assert.Same(failure, await Record.ExceptionAsync(ReadMore));
        Assert.Equal(3, source.ReadBytes);
        var calls = source.ReadCalls;
        Assert.Same(failure, await Record.ExceptionAsync(ReadMore));
        Assert.Equal(calls, source.ReadCalls);
        Assert.Equal(3, source.ReadBytes);
    }

    [Fact]
    public async Task MaximumIntegerLimitStillRejectsItsExtraProbeByte()
    {
        // Count-only source and one reused 64 KiB buffer: no multi-gigabyte
        // allocation, content generation, or disk/network read is performed.
        using var source = new CountOnlySource((long)int.MaxValue + 1);
        await using var bounded = new BoundedReadStream(source, int.MaxValue, () => new IOException("limit"));
        var buffer = new byte[64 * 1024];
        long accepted = 0;
        while (accepted < int.MaxValue)
        {
            var count = (int)Math.Min(buffer.Length, int.MaxValue - accepted);
            accepted += await bounded.ReadAsync(buffer.AsMemory(0, count), TestContext.Current.CancellationToken);
        }
        Assert.Equal(int.MaxValue, accepted);
        await Assert.ThrowsAsync<IOException>(async () =>
            await bounded.ReadAsync(buffer.AsMemory(0, 1), TestContext.Current.CancellationToken));
        Assert.Equal((long)int.MaxValue + 1, source.ReadBytes);
        var calls = source.ReadCalls;
        await Assert.ThrowsAsync<IOException>(async () =>
            await bounded.ReadAsync(buffer.AsMemory(0, 1), TestContext.Current.CancellationToken));
        Assert.Equal(calls, source.ReadCalls);
    }

    [Fact]
    public async Task ZeroQuotaAllowsEmptyInputButNotOneByteOfData()
    {
        using var empty = new TestSource([]);
        await using var emptyBound = new BoundedReadStream(empty, 0, () => new IOException("limit"));
        Assert.Equal(0, await emptyBound.ReadAsync(Memory<byte>.Empty, TestContext.Current.CancellationToken));
        Assert.Equal(0, empty.ReadCalls);
        Assert.Equal(0, await emptyBound.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken));
        using var nonempty = new TestSource([1]);
        await using var bound = new BoundedReadStream(nonempty, 0, () => new IOException("limit"));
        await Assert.ThrowsAsync<IOException>(async () =>
            await bound.ReadAsync(new byte[1], 0, 1, TestContext.Current.CancellationToken));
        Assert.Equal(1, nonempty.ReadBytes);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, -1)]
    [InlineData(2, 1)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(1, int.MaxValue)]
    public async Task InvalidArrayRangesDoNotReachTheSource(int offset, int count)
    {
        using var source = new TestSource([1]);
        await using var bounded = new BoundedReadStream(source, 1, () => new IOException("limit"));
        Assert.ThrowsAny<ArgumentException>(() =>
        {
            _ = bounded.ReadAsync(new byte[2], offset, count, TestContext.Current.CancellationToken);
        });
        Assert.Equal(0, source.ReadCalls);
        Assert.Equal(1, await bounded.ReadAsync(new byte[1], 0, 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ConstructorAndNullArrayValidationDoNotDisposeTheCallersInput()
    {
        using var source = new TestSource([1]);
        Assert.Throws<ArgumentNullException>(() => new BoundedReadStream(null!, 1, () => new IOException()));
        Assert.Throws<ArgumentNullException>(() => new BoundedReadStream(source, 1, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedReadStream(source, -1, () => new IOException()));
        using var bounded = new BoundedReadStream(source, 1, () => new IOException(), leaveOpen: true);
        Assert.Throws<ArgumentNullException>(() => { _ = bounded.ReadAsync(null!, 0, 1, CancellationToken.None); });
        Assert.True(source.CanRead);
        Assert.Equal(0, source.ReadCalls);
        Assert.Equal(0, source.DisposeCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CallerCancellationIsHonoredBeforeAnInputThatIgnoresIt(int length)
    {
        using var source = new TestSource([1]);
        await using var bounded = new BoundedReadStream(source, 1, () => new IOException());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await bounded.ReadAsync(new byte[length].AsMemory(), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await bounded.ReadAsync(new byte[length], 0, length, cancelled.Token));
        Assert.Equal(0, source.ReadCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisposedWrapperCannotReadRegardlessOfInnerOwnership(bool leaveOpen, bool asyncFirst)
    {
        using var source = new TestSource([1, 2]);
        var bounded = new BoundedReadStream(source, 2, () => new IOException(), leaveOpen);
        Assert.Equal(1, await bounded.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken));
        if (asyncFirst) await bounded.DisposeAsync();
        else bounded.Dispose();
        bounded.Dispose();
        await bounded.DisposeAsync();
        Assert.False(bounded.CanRead);
        Assert.Equal(leaveOpen, source.CanRead);
        Assert.Equal(leaveOpen ? 0 : 1, source.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await bounded.ReadAsync(Memory<byte>.Empty, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await bounded.ReadAsync(new byte[1], 0, 1, TestContext.Current.CancellationToken));
        Assert.Equal(1, source.ReadCalls);
        if (leaveOpen) Assert.Equal(1, await source.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InnerDisposalFailureDoesNotReopenOrDisposeItAgain(bool asyncFirst)
    {
        var expected = new IOException("dispose failure");
        var source = new TestSource([1]) { DisposalFailure = expected };
        var bounded = new BoundedReadStream(source, 1, () => new IOException());
        var actual = await Record.ExceptionAsync(async () =>
        {
            if (asyncFirst) await bounded.DisposeAsync();
            else bounded.Dispose();
        });
        Assert.Same(expected, actual);
        Assert.Equal(1, source.DisposeCalls);
        Assert.False(bounded.CanRead);
        bounded.Dispose();
        await bounded.DisposeAsync();
        Assert.Equal(1, source.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await bounded.ReadAsync(new byte[1].AsMemory(), TestContext.Current.CancellationToken));
    }

    private abstract class AsyncSource : Stream
    {
        public int ReadCalls { get; protected set; }
        public long ReadBytes { get; protected set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Unexpected synchronous fallback");
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TestSource(byte[] content) : AsyncSource
    {
        internal int DisposeCalls { get; private set; }
        internal Exception? DisposalFailure { get; init; }
        private bool _disposed;
        public override bool CanRead => !_disposed;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReadCalls++;
            var count = Math.Min(buffer.Length, content.Length - (int)ReadBytes);
            content.AsMemory((int)ReadBytes, count).CopyTo(buffer);
            ReadBytes += count;
            return ValueTask.FromResult(count); // deliberately does not honor cancellation
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                DisposeCalls++;
                if (DisposalFailure is not null) throw DisposalFailure;
            }
            base.Dispose(disposing);
        }
    }

    private sealed class CountOnlySource(long total) : AsyncSource
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            var count = (int)Math.Min(buffer.Length, total - ReadBytes);
            ReadBytes += count;
            return ValueTask.FromResult(count);
        }
    }
}
