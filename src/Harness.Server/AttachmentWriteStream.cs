// Both inbound attachments and synthesized audio are written into caller-owned
// buffers. Keep their quota accounting in one place while callers own the error
// category and message. Disposing this wrapper never closes that buffer.
internal sealed class AttachmentWriteStream(
    Stream destination, long maximum, Func<Exception> limitExceeded) : Stream
{
    private long _length;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _length;
    public override long Position
    {
        get => _length;
        set => throw new NotSupportedException();
    }

    public override void Flush() => destination.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) =>
        destination.FlushAsync(cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
    {
        Reserve(count);
        destination.Write(buffer, offset, count);
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Reserve(buffer.Length);
        await destination.WriteAsync(buffer, cancellationToken);
    }

    private void Reserve(int count)
    {
        // Reserve before forwarding, as both original writers did: a failed
        // downstream write does not grant a caller another attempt at its quota.
        if (count < 0 || _length > maximum - count) throw limitExceeded();
        _length += count;
    }

    protected override void Dispose(bool disposing) { }
    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
