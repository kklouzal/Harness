using System.Buffers.Binary;
using System.IO.Compression;

/// <summary>
/// A workspace picture that an image tool sends to the provider, and its size as it is shown: a camera's EXIF
/// orientation, which the provider applies when it decodes the file, may exchange width and height.
/// </summary>
internal sealed record SourceImage(byte[] Content, int Width, int Height)
{
    internal const int MaxBytes = 12 * 1024 * 1024;

    /// <summary>Checks the container and its size without decoding pixels; <paramref name="argument"/> names the tool argument in errors.</summary>
    internal static SourceImage Read(byte[] content, string argument)
    {
        if (MediaViewTool.TryDetectMediaType(content) is not ("image/png" or "image/jpeg" or "image/webp") and var other)
            throw new IOException($"{argument} must be a PNG, JPEG or WebP image{(other is null ? "" : $", not {other}")}.");
        var mediaType = MediaViewTool.TryDetectMediaType(content)!;
        (int Width, int Height) size;
        try { size = GeneratedImageSanitizer.Inspect(content, mediaType); }
        catch (IOException exception) { throw new IOException($"{argument}: {exception.Message}", exception); }
        return Orientation(Exif(content, mediaType)) >= 5
            ? new(content, size.Height, size.Width)
            : new(content, size.Width, size.Height);
    }

    // The container was inspected, so its segment lengths are sound up to the pixel data.
    private static ReadOnlySpan<byte> Exif(ReadOnlySpan<byte> content, string mediaType)
    {
        ReadOnlySpan<byte> prefix = "Exif\0\0"u8;
        var found = ReadOnlySpan<byte>.Empty;
        if (mediaType == "image/jpeg")
            for (var offset = 2; offset + 4 <= content.Length && content[offset] == 0xff;)
            {
                var marker = content[offset + 1];
                if (marker == 0xff) { offset++; continue; }
                if (marker is 0xda or 0xd9) break;
                var size = BinaryPrimitives.ReadUInt16BigEndian(content[(offset + 2)..]);
                var data = content.Slice(offset + 4, size - 2);
                if (marker == 0xe1 && data.StartsWith(prefix)) { found = data; break; }
                offset += size + 2;
            }
        else if (mediaType == "image/png")
            for (var offset = 8; offset + 12 <= content.Length;)
            {
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(content[offset..]);
                var type = content.Slice(offset + 4, 4);
                if (type.SequenceEqual("eXIf"u8)) { found = content.Slice(offset + 8, size); break; }
                if (type.SequenceEqual("IEND"u8)) break;
                offset += size + 12;
            }
        else
            for (var offset = 12; offset + 8 <= content.Length;)
            {
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(content[(offset + 4)..]);
                if (size < 0 || size > content.Length - offset - 8) break;
                if (content.Slice(offset, 4).SequenceEqual("EXIF"u8)) { found = content.Slice(offset + 8, size); break; }
                offset += size + (size & 1) + 8;
            }
        return found.StartsWith(prefix) ? found[prefix.Length..] : found;
    }

    // TIFF tag 274 of the first directory: 1 (upright) unless it says otherwise. 5 to 8 lie on their side.
    private static int Orientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) return 1;
        var little = tiff.StartsWith("II"u8);
        if (!little && !tiff.StartsWith("MM"u8)) return 1;
        var directory = Read32(tiff[4..]);
        if (directory > (uint)tiff.Length - 2) return 1;
        var entries = tiff[(int)directory..];
        var count = Read16(entries);
        for (var index = 0; index < count && entries.Length >= 14 + index * 12; index++)
        {
            var entry = entries.Slice(2 + index * 12, 12);
            if (Read16(entry) == 274) return Read16(entry[8..]) is >= 1 and <= 8 and var value ? value : 1;
        }
        return 1;

        ushort Read16(ReadOnlySpan<byte> bytes) => little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
        uint Read32(ReadOnlySpan<byte> bytes) => little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }
}

/// <summary>A rectangle of a picture in percent of its width and height, from its top left corner.</summary>
internal readonly record struct ImageArea(double Left, double Top, double Right, double Bottom)
{
    internal bool IsValid => Left >= 0 && Top >= 0 && Right <= 100 && Bottom <= 100 && Left < Right && Top < Bottom;

    /// <summary>A grayscale PNG of the given size: white inside the areas (every pixel they touch), black elsewhere.</summary>
    internal static byte[] Mask(int width, int height, IReadOnlyList<ImageArea> areas)
    {
        var boxes = areas.Select(area => (
            Left: First(area.Left, width), Right: End(area.Right, width), Top: First(area.Top, height), Bottom: End(area.Bottom, height))).ToArray();
        using var pixels = new MemoryStream();
        using (var compressed = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[width + 1]; // Each PNG row starts with its filter type, 0: none.
            for (var y = 0; y < height; y++)
            {
                row.AsSpan().Clear();
                foreach (var box in boxes)
                    if (y >= box.Top && y < box.Bottom) row.AsSpan(1 + box.Left, box.Right - box.Left).Fill(255);
                compressed.Write(row);
            }
        }
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)height);
        header[8] = 8; // Bits per pixel; color type 0 is grayscale.
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        GeneratedImageSanitizer.WritePngChunk(output, "IHDR"u8, header);
        GeneratedImageSanitizer.WritePngChunk(output, "IDAT"u8, pixels.GetBuffer().AsSpan(0, (int)pixels.Length));
        GeneratedImageSanitizer.WritePngChunk(output, "IEND"u8, []);
        return output.ToArray();

        static int First(double percent, int size) => Math.Min((int)Math.Floor(percent * size / 100), size - 1);
        static int End(double percent, int size) => Math.Clamp((int)Math.Ceiling(percent * size / 100), 1, size);
    }
}
