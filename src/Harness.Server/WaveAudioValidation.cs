using System.Buffers.Binary;

// Validates the requested RIFF/WAVE container while it is streamed. Codec data
// remains opaque; only PCM/float frame boundaries are checked. The destination
// may contain a partial response on failure, and callers publish only on success.
internal sealed class WaveAudioValidation(int maximumBytes = ProviderSpeechContract.MaxAudioBytes,
    string invalidMessage = "Text-to-speech provider returned invalid or truncated WAV audio.",
    string oversizedMessage = "Text-to-speech provider response exceeded the 25 MiB limit.")
{
    private enum Stage { FileHeader, ChunkHeader, ChunkBody, Padding, StreamingData }
    private enum Chunk { Other, Format, Data }

    private readonly byte[] _header = new byte[40];
    private Stage _stage;
    private Chunk _chunk;
    private int _headerLength;
    private int _total;
    private int _position;
    private long? _fileLength;
    private uint _chunkLength;
    private uint _remaining;
    private bool _hasFormat;
    private int _frameAlignment;
    private long _audioBytes;

    // After Complete succeeds, a nonzero frame alignment certifies recognized
    // PCM/IEEE-float payload framing. Opaque codecs deliberately have no such
    // decoded-size proof; existing speech streaming still accepts them.
    internal bool IsUncompressed => _frameAlignment != 0;

    // The format chunk's fields, once it has been read.
    internal int Channels { get; private set; }
    internal uint SampleRate { get; private set; }
    internal uint ByteRate { get; private set; }

    /// <summary>The declared length of the data chunk once its header has been read; null before it or while streaming.</summary>
    internal long? DeclaredDataBytes { get; private set; }

    /// <summary>The audio payload bytes consumed so far.</summary>
    internal long AudioBytes => _audioBytes;

    /// <summary>True once the data chunk's header has been read: everything a decoder needs to know is validated.</summary>
    internal bool InData => _stage == Stage.StreamingData || _stage == Stage.ChunkBody && _chunk == Chunk.Data;

    internal void Consume(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > maximumBytes - _total)
            throw new ProviderProtocolException(oversizedMessage);
        _total += bytes.Length;
        if (_fileLength is { } length && _total > length) throw InvalidWave();

        while (!bytes.IsEmpty)
        {
            if (_stage is Stage.FileHeader or Stage.ChunkHeader)
            {
                var required = _stage == Stage.FileHeader ? 12 : 8;
                var take = Math.Min(required - _headerLength, bytes.Length);
                bytes[..take].CopyTo(_header.AsSpan(_headerLength));
                _headerLength += take;
                _position += take;
                bytes = bytes[take..];
                if (_headerLength != required) continue;
                if (_stage == Stage.FileHeader) ReadFileHeader();
                else ReadChunkHeader();
            }
            else if (_stage == Stage.ChunkBody)
            {
                var take = (int)Math.Min(_remaining, (uint)bytes.Length);
                if (_chunk == Chunk.Format)
                {
                    var capture = Math.Min(_header.Length - _headerLength, take);
                    bytes[..capture].CopyTo(_header.AsSpan(_headerLength));
                    _headerLength += capture;
                }
                else if (_chunk == Chunk.Data) _audioBytes += take;
                _remaining -= (uint)take;
                _position += take;
                bytes = bytes[take..];
                if (_remaining == 0) FinishChunk();
            }
            else if (_stage == Stage.Padding)
            {
                _position++;
                bytes = bytes[1..];
                _stage = Stage.ChunkHeader;
            }
            else
            {
                _audioBytes += bytes.Length;
                _position += bytes.Length;
                bytes = [];
            }
        }
    }

    internal void Complete()
    {
        if (_fileLength is { } length && _total != length
            || !_hasFormat || _audioBytes == 0
            || _stage is not (Stage.ChunkHeader or Stage.StreamingData)
            || _stage == Stage.ChunkHeader && _headerLength != 0
            || _stage == Stage.StreamingData && _frameAlignment != 0 && _audioBytes % _frameAlignment != 0)
            throw InvalidWave();
    }

    private void ReadFileHeader()
    {
        if (!_header.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !_header.AsSpan(8, 4).SequenceEqual("WAVE"u8)) throw InvalidWave();
        var size = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(4));
        // FFmpeg's unseekable WAV muxer uses UINT32_MAX until EOF. Retain the
        // byte cap and framing checks instead of treating this as an allocation.
        if (size != uint.MaxValue)
        {
            if (size < 4 || (long)size + 8 > maximumBytes) throw InvalidWave();
            _fileLength = (long)size + 8;
            if (_total > _fileLength) throw InvalidWave();
        }
        _headerLength = 0;
        _stage = Stage.ChunkHeader;
    }

    private void ReadChunkHeader()
    {
        _chunk = _header.AsSpan(0, 4).SequenceEqual("fmt "u8) ? Chunk.Format
            : _header.AsSpan(0, 4).SequenceEqual("data"u8) ? Chunk.Data : Chunk.Other;
        _chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(4));
        if (_chunk == Chunk.Format && (_hasFormat || _chunkLength < 14)
            || _chunk == Chunk.Data && !_hasFormat) throw InvalidWave();
        if (_chunkLength == uint.MaxValue)
        {
            if (_fileLength is not null || _chunk != Chunk.Data) throw InvalidWave();
            _stage = Stage.StreamingData;
        }
        else
        {
            var paddedLength = (long)_chunkLength + (_chunkLength & 1);
            if (paddedLength > maximumBytes - _position
                || _fileLength is { } length && paddedLength > length - _position
                || _chunk == Chunk.Data && _frameAlignment != 0 && _chunkLength % _frameAlignment != 0)
                throw InvalidWave();
            _remaining = _chunkLength;
            _stage = Stage.ChunkBody;
            if (_chunk == Chunk.Data) DeclaredDataBytes = _chunkLength;
        }
        _headerLength = 0;
        if (_stage == Stage.ChunkBody && _remaining == 0) FinishChunk();
    }

    private void FinishChunk()
    {
        if (_chunk == Chunk.Format)
        {
            ReadFormat();
            _hasFormat = true;
        }
        _headerLength = 0;
        _stage = (_chunkLength & 1) != 0 ? Stage.Padding : Stage.ChunkHeader;
    }

    private void ReadFormat()
    {
        var format = BinaryPrimitives.ReadUInt16LittleEndian(_header);
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(2));
        var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(4));
        var byteRate = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(8));
        var alignment = BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(12));
        if (format == 0 || channels == 0 || sampleRate == 0 || alignment == 0)
            throw InvalidWave();
        if (format == 0xfffe)
        {
            if (_chunkLength < 40) throw InvalidWave();
            var extra = BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(16));
            if (extra < 22 || (uint)extra + 18 > _chunkLength) throw InvalidWave();
            var containerBits = BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(14));
            if (containerBits % 8 != 0) throw InvalidWave();
            // The standard PCM/float subtype GUIDs share this suffix. Other
            // valid subtype GUIDs remain opaque, including vendor codecs.
            if (_header.AsSpan(28, 12).SequenceEqual(
                    (ReadOnlySpan<byte>)[0, 0, 16, 0, 128, 0, 0, 170, 0, 56, 155, 113]))
            {
                var subtype = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(24));
                if (subtype is 1 or 3)
                {
                    format = (ushort)subtype;
                    var validBits = BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(18));
                    // Float32/64 have a full-width IEEE representation. A
                    // smaller declared width selects a different decoder/layout
                    // in FFmpeg; PCM alone supports reduced valid precision.
                    if (validBits == 0 || validBits > containerBits
                        || format == 3 && validBits != containerBits) throw InvalidWave();
                }
            }
        }
        if (format is not (1 or 3)) return;
        if (_chunkLength < 16) throw InvalidWave();
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(14));
        if (bits == 0 || format == 3 && bits is not (32 or 64)
            || (long)channels * ((bits + 7) / 8) != alignment
            || (ulong)sampleRate * alignment != byteRate) throw InvalidWave();
        _frameAlignment = alignment;
        (Channels, SampleRate, ByteRate) = (channels, sampleRate, byteRate);
    }

    private ProviderProtocolException InvalidWave() => new(invalidMessage);
}
