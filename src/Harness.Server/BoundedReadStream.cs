// Async-only wrapper: every supported read overload uses one byte bound. The
// extra probe byte distinguishes exact-limit EOF from an oversized response.
internal sealed class BoundedReadStream(
    Stream inner,
    int maxBytes,
    Func<Exception> limitExceptionFactory,
    bool leaveOpen = false) : Stream
{
    private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly int _maxBytes = maxBytes >= 0 ? maxBytes : throw new ArgumentOutOfRangeException(nameof(maxBytes));
    private readonly Func<Exception> _limitExceptionFactory = limitExceptionFactory ?? throw new ArgumentNullException(nameof(limitExceptionFactory));
    private long _read; // The overflow probe may be int.MaxValue + 1.
    private bool _disposed;

    public override bool CanRead => !_disposed && _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        var allowed = (int)Math.Min(buffer.Length, (long)_maxBytes + 1 - _read);
        if (allowed <= 0) throw _limitExceptionFactory();
        var read = await _inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
        _read += read;
        if (_read > _maxBytes) throw _limitExceptionFactory();
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (!leaveOpen) _inner.Dispose();
            }
        }
        finally { base.Dispose(disposing); }
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!leaveOpen) await _inner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // Base disposal calls this wrapper's Dispose(bool), which is now
            // inert; an inner failure must not cause a second disposal attempt.
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
