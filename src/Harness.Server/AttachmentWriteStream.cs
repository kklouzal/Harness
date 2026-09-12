// Both inbound attachments and synthesized audio use caller-owned buffers.
// This wrapper owns its quota and lifetime, never the underlying destination.
internal sealed class AttachmentWriteStream(
    Stream destination, long maximum, Func<Exception> limitExceeded) : Stream
{
    private readonly Stream _destination = destination ?? throw new ArgumentNullException(nameof(destination));
    private readonly long _maximum = maximum >= 0 ? maximum : throw new ArgumentOutOfRangeException(nameof(maximum));
    private readonly Func<Exception> _limitExceeded = limitExceeded ?? throw new ArgumentNullException(nameof(limitExceeded));
    private long _length;
    private bool _disposed;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !_disposed && _destination.CanWrite;
    public override long Length
    {
        get { ThrowIfDisposed(); return _length; }
    }
    public override long Position
    {
        get => Length;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
        ThrowIfDisposed();
        _destination.Flush();
    }
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _destination.FlushAsync(cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Reserve(count);
        _destination.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Reserve(buffer.Length);
        _destination.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
        Span<byte> buffer = stackalloc byte[1];
        buffer[0] = value;
        Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Reserve(buffer.Length);
        await _destination.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    private void Reserve(int count)
    {
        ThrowIfDisposed();
        // A valid attempt reserves before forwarding, including a downstream
        // failure/cancellation. Invalid array ranges must not consume capacity.
        if (_length > _maximum - count) throw _limitExceeded();
        _length += count;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
