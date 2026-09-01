internal sealed class BoundedReadStream(
    Stream inner,
    int maxBytes,
    Func<Exception> limitExceptionFactory,
    bool leaveOpen = false) : Stream
{
    private int _read;
    private bool _innerDisposed;

    public override bool CanRead => !_innerDisposed && inner.CanRead;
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

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        var allowed = (int)Math.Min(buffer.Length, (long)maxBytes + 1 - _read);
        if (allowed <= 0) throw limitExceptionFactory();
        var read = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
        _read += read;
        if (_read > maxBytes) throw limitExceptionFactory();
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_innerDisposed)
        {
            if (!leaveOpen) inner.Dispose();
            _innerDisposed = true;
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_innerDisposed)
        {
            if (!leaveOpen) await inner.DisposeAsync().ConfigureAwait(false);
            _innerDisposed = true;
        }
        await base.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
