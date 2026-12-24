using System.Buffers.Binary;

// Container sanitization, not a pixel decoder: preserve compressed pixels, discard all
// descriptive/profile metadata and bytes after the image terminator. Never persist the
// provider's original bytes. Unsupported structural features fail closed.
internal static class GeneratedImageSanitizer
{
    private static readonly uint[] CrcTable = CreateCrcTable();

    internal static ProviderGeneratedImage Sanitize(ProviderGeneratedImage image)
    {
        ProviderImageGenerationContract.Validate(image);
        using var output = new MemoryStream(image.Content.Length);
        switch (image.MediaType)
        {
            case "image/png": SanitizePng(image.Content, output, Dimensions); break;
            case "image/jpeg": SanitizeJpeg(image.Content, output, Dimensions); break;
            case "image/webp": SanitizeWebp(image.Content, output, Dimensions); break;
            default: throw Invalid();
        }
        return image with { Content = output.ToArray() };

        void Dimensions(uint width, uint height)
        {
            if (width != image.Width || height != image.Height)
                throw new ProviderProtocolException($"Generated image is {width}×{height} instead of {image.Width}×{image.Height}; it was not saved or attached.");
        }
    }

    /// <summary>
    /// A user-supplied static PNG (feedback screenshots): the same structural validation, keeping the compressed pixels and
    /// dropping every ancillary chunk (text, EXIF, color profiles, timestamps). <paramref name="dimensions"/> sees the IHDR
    /// size before any pixel data is read and throws to refuse it. A malformed container throws
    /// <see cref="ProviderProtocolException"/>. Nothing is decoded.
    /// </summary>
    internal static byte[] SanitizeUploadedPng(byte[] content, Action<uint, uint> dimensions)
    {
        using var output = new MemoryStream(content.Length);
        SanitizePng(content, output, dimensions);
        return output.ToArray();
    }

    private static ProviderProtocolException Invalid() => new(
        "Generated image is malformed, unsupported or animated; it was not saved or attached.");

    // enforceLimits false reads an image over the model limits, which compression can fix; the
    // structural checks still apply.
    internal static (int Width, int Height) Inspect(byte[] content, string mediaType, bool enforceLimits = true)
    {
        var width = 0;
        var height = 0;
        void Check(uint w, uint h)
        {
            if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue
                || enforceLimits && (w > 8192 || h > 8192 || (ulong)w * h > 16_777_216)
                || width != 0 && (width != w || height != h))
                throw new IOException("Image dimensions must be at most 8192 per side and 16 megapixels, with consistent headers.");
            width = (int)w;
            height = (int)h;
        }
        try
        {
            // Only WebP needs a buffer to rewrite its RIFF length. Inspection
            // discards sanitized bytes; PNG/JPEG can validate into a null sink.
            using var output = mediaType == "image/webp" ? new MemoryStream(content.Length) : null;
            switch (mediaType)
            {
                case "image/png": SanitizePng(content, Stream.Null, Check); break;
                case "image/jpeg": SanitizeJpeg(content, Stream.Null, Check); break;
                case "image/webp": SanitizeWebp(content, output!, Check); break;
                default: throw new IOException("media_view supports static PNG, JPEG and WebP images.");
            }
        }
        catch (ProviderProtocolException)
        {
            throw new IOException("Image container is malformed, animated or unsupported; no visual input was supplied.");
        }
        if (width == 0) throw new IOException("Image dimensions were unavailable.");
        return (width, height);
    }

    private static void SanitizePng(ReadOnlySpan<byte> source, Stream output, Action<uint, uint> dimensions)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!source.StartsWith(signature)) throw Invalid();
        output.Write(signature);
        var offset = 8;
        var header = false;
        var palette = false;
        var transparency = false;
        var pixels = false;
        var pixelBytes = 0;
        var pixelsEnded = false;
        byte color = 0, depth = 0;
        var paletteEntries = 0;
        while (source.Length - offset >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(source[offset..]);
            if (length > source.Length - offset - 12) throw Invalid();
            var size = (int)length;
            var type = source.Slice(offset + 4, 4);
            foreach (var letter in type)
                if (letter is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z')) throw Invalid();
            if ((type[2] & 32) != 0 || Crc(source.Slice(offset + 4, size + 4))
                != BinaryPrimitives.ReadUInt32BigEndian(source.Slice(offset + size + 8, 4))) throw Invalid();
            var data = source.Slice(offset + 8, size);
            var keep = true;
            if (!header && !type.SequenceEqual("IHDR"u8)) throw Invalid();
            if (type.SequenceEqual("IHDR"u8))
            {
                if (header || size != 13) throw Invalid();
                dimensions(BinaryPrimitives.ReadUInt32BigEndian(data), BinaryPrimitives.ReadUInt32BigEndian(data[4..]));
                depth = data[8]; color = data[9];
                if (!(color switch
                {
                    0 => depth is 1 or 2 or 4 or 8 or 16,
                    2 or 4 or 6 => depth is 8 or 16,
                    3 => depth is 1 or 2 or 4 or 8,
                    _ => false
                }) || data[10] != 0 || data[11] != 0 || data[12] > 1) throw Invalid();
                header = true;
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (palette || pixels || transparency || color is 0 or 4 || size is < 3 or > 768 || size % 3 != 0) throw Invalid();
                paletteEntries = size / 3;
                if (color == 3 && paletteEntries > 1 << depth) throw Invalid();
                palette = true;
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (transparency || pixels || !(color switch
                {
                    0 => size == 2,
                    2 => size == 6,
                    3 => palette && size > 0 && size <= paletteEntries,
                    _ => false
                })) throw Invalid();
                transparency = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (pixelsEnded || (color == 3 && !palette)) throw Invalid();
                pixels = true;
                pixelBytes += size;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!pixels || pixelBytes == 0 || size != 0) throw Invalid();
                output.Write(source.Slice(offset, size + 12));
                return;
            }
            else
            {
                if ((type[0] & 32) == 0 || type.SequenceEqual("acTL"u8)
                    || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8)) throw Invalid();
                keep = false;
                if (pixels) pixelsEnded = true;
            }
            if (keep) output.Write(source.Slice(offset, size + 12));
            offset += size + 12;
        }
        throw Invalid();
    }

    private static void SanitizeJpeg(ReadOnlySpan<byte> source, Stream output, Action<uint, uint> dimensions)
    {
        if (!source.StartsWith(new byte[] { 0xff, 0xd8 })) throw Invalid();
        output.Write(source[..2]);
        var offset = 2;
        var frame = false;
        var scan = false;
        while (offset < source.Length)
        {
            if (source[offset++] != 0xff) throw Invalid();
            while (offset < source.Length && source[offset] == 0xff) offset++;
            if (offset >= source.Length) throw Invalid();
            var marker = source[offset++];
            if (marker == 0xd9)
            {
                if (!frame || !scan) throw Invalid();
                output.WriteByte(0xff); output.WriteByte(marker);
                return;
            }
            if (source.Length - offset < 2) throw Invalid();
            var size = BinaryPrimitives.ReadUInt16BigEndian(source[offset..]);
            if (size < 2 || size > source.Length - offset) throw Invalid();
            var data = source.Slice(offset + 2, size - 2);
            var keep = true;
            if (marker is >= 0xe0 and <= 0xef or 0xfe)
            {
                // Adobe RGB/CMYK transforms need interpretation; do not silently change colors.
                if (marker == 0xee && data.StartsWith("Adobe"u8)
                    && (data.Length != 12 || data[11] != 1)) throw Invalid();
                keep = false;
            }
            else if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (frame || data.Length < 6 || data[0] != 8 || data[5] is not (1 or 3)
                    || data.Length != 6 + 3 * data[5]) throw Invalid();
                dimensions(BinaryPrimitives.ReadUInt16BigEndian(data[3..]), BinaryPrimitives.ReadUInt16BigEndian(data[1..]));
                frame = true;
            }
            else if (marker == 0xda)
            {
                if (!frame || data.Length < 6 || data[0] is < 1 or > 3 || data.Length != 4 + 2 * data[0]) throw Invalid();
                scan = true;
            }
            else if (marker is not (0xc4 or 0xdb or 0xdd)) throw Invalid();
            else if (data.Length == 0 || marker == 0xdd && data.Length != 2) throw Invalid();
            if (keep)
            {
                output.WriteByte(0xff); output.WriteByte(marker);
                output.Write(source.Slice(offset, size));
            }
            offset += size;
            if (marker != 0xda) continue;
            var start = offset;
            while (offset < source.Length)
            {
                if (source[offset] != 0xff) { offset++; continue; }
                var end = offset + 1;
                while (end < source.Length && source[end] == 0xff) end++;
                if (end >= source.Length) throw Invalid();
                if (source[end] == 0 || source[end] is >= 0xd0 and <= 0xd7) { offset = end + 1; continue; }
                break;
            }
            output.Write(source[start..offset]);
        }
        throw Invalid();
    }

    private static void SanitizeWebp(ReadOnlySpan<byte> source, MemoryStream output, Action<uint, uint> dimensions)
    {
        if (source.Length < 20 || !source[..4].SequenceEqual("RIFF"u8)
            || !source.Slice(8, 4).SequenceEqual("WEBP"u8)) throw Invalid();
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(source[4..]);
        if (riffSize < 12 || riffSize > source.Length - 8 || (riffSize & 1) != 0) throw Invalid();
        var limit = (int)riffSize + 8;
        output.Write(source[..12]);
        var offset = 12;
        var extended = false;
        var alpha = false;
        var pixels = false;
        var imageAlpha = false;
        uint canvasWidth = 0, canvasHeight = 0;
        byte flags = 0;
        while (offset < limit)
        {
            if (limit - offset < 8) throw Invalid();
            var type = source.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(source[(offset + 4)..]);
            if (length > limit - offset - 8) throw Invalid();
            var size = (int)length;
            var padded = size + (size & 1);
            if (padded > limit - offset - 8) throw Invalid();
            var data = source.Slice(offset + 8, size);
            var keep = true;
            if (type.SequenceEqual("VP8X"u8))
            {
                if (offset != 12 || size != 10 || data[1] != 0 || data[2] != 0 || data[3] != 0
                    || (data[0] & 0xc3) != 0) throw Invalid(); // Includes animation and reserved bits.
                canvasWidth = Read24(data[4..]) + 1;
                canvasHeight = Read24(data[7..]) + 1;
                dimensions(canvasWidth, canvasHeight);
                flags = data[0]; extended = true;
                output.Write(source.Slice(offset, 8));
                output.WriteByte((byte)(flags & 0x10)); // Only alpha survives; strip ICC/EXIF/XMP flags.
                output.Write(data[1..]);
                keep = false;
            }
            else if (type.SequenceEqual("ALPH"u8))
            {
                if (!extended || pixels || alpha || size < 2 || (data[0] & 0xc0) != 0
                    || (data[0] & 3) > 1 || ((data[0] >> 4) & 3) > 1
                    || (data[0] & 3) == 0 && (ulong)size != 1 + (ulong)canvasWidth * canvasHeight) throw Invalid();
                alpha = true;
            }
            else if (type.SequenceEqual("VP8 "u8))
            {
                if (pixels || size < 10 || (data[0] & 1) != 0
                    || (data[7] & 0xc0) != 0 || (data[9] & 0xc0) != 0
                    || !data.Slice(3, 3).SequenceEqual(new byte[] { 0x9d, 1, 0x2a })) throw Invalid();
                dimensions((uint)(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3fff),
                    (uint)(BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3fff));
                pixels = true; imageAlpha = alpha;
            }
            else if (type.SequenceEqual("VP8L"u8))
            {
                if (pixels || alpha || size < 5 || data[0] != 0x2f) throw Invalid();
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
                if ((bits >> 29) != 0) throw Invalid();
                dimensions((bits & 0x3fff) + 1, ((bits >> 14) & 0x3fff) + 1);
                pixels = true; imageAlpha = (bits & (1u << 28)) != 0;
            }
            else
            {
                if (type.SequenceEqual("ANIM"u8) || type.SequenceEqual("ANMF"u8)) throw Invalid();
                keep = false;
            }
            if (keep)
            {
                output.Write(source.Slice(offset, size + 8));
                if ((size & 1) != 0) output.WriteByte(0); // Padding is not a metadata channel.
            }
            offset += padded + 8;
        }
        if (!pixels || extended && ((flags & 0x10) != 0) != imageAlpha) throw Invalid();
        BinaryPrimitives.WriteUInt32LittleEndian(output.GetBuffer().AsSpan(4, 4), (uint)output.Length - 8);
    }

    internal static void WritePngChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        output.Write(number);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc(Crc(uint.MaxValue, type), data));
        output.Write(number);
    }

    private static uint Read24(ReadOnlySpan<byte> bytes) => (uint)(bytes[0] | bytes[1] << 8 | bytes[2] << 16);

    private static uint Crc(ReadOnlySpan<byte> bytes) => ~Crc(uint.MaxValue, bytes);

    private static uint Crc(uint value, ReadOnlySpan<byte> bytes)
    {
        foreach (var item in bytes) value = CrcTable[(byte)(value ^ item)] ^ (value >> 8);
        return value;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xedb88320u ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        return table;
    }
}
