using System.Buffers.Binary;

/// <summary>
/// Empties the metadata of a generated MP4 file in place: the video server writes the whole request into it, prompt and file names
/// included, and the file goes to chats like any attachment. As for pictures (<see cref="GeneratedImageSanitizer"/>), nothing is
/// encoded again: a metadata box becomes a free one of the same size, so every offset in the file stays right.
/// </summary>
internal static class GeneratedVideoSanitizer
{
    /// <exception cref="IOException">The boxes do not add up to an MP4 file with a movie in it.</exception>
    internal static void ClearMetadata(Span<byte> file)
    {
        if (!Clear(file, "ftyp"u8)) throw Broken();
    }

    // True when the boxes hold a movie. inside: the box they are in; the file itself begins with "ftyp".
    private static bool Clear(Span<byte> boxes, ReadOnlySpan<byte> inside)
    {
        var top = inside.SequenceEqual("ftyp"u8);
        if (top && (boxes.Length < 8 || !boxes.Slice(4, 4).SequenceEqual(inside))) throw Broken();
        var movie = false;
        while (boxes.Length > 0)
        {
            if (boxes.Length < 8) throw Broken();
            var (header, size) = (8, (long)BinaryPrimitives.ReadUInt32BigEndian(boxes));
            if (size == 1) // The size follows the type.
                (header, size) = boxes.Length >= 16 ? (16, BinaryPrimitives.ReadInt64BigEndian(boxes[8..])) : throw Broken();
            else if (size == 0 && top) size = boxes.Length; // To the end of the file.
            if (size < header || size > boxes.Length) throw Broken();
            var type = boxes.Slice(4, 4);
            var content = boxes[header..(int)size];
            if (type.SequenceEqual("udta"u8) || type.SequenceEqual("meta"u8) || type.SequenceEqual("uuid"u8))
            {
                "free"u8.CopyTo(type);
                content.Clear();
            }
            else if (top && type.SequenceEqual("moov"u8))
            {
                Clear(content, "moov"u8);
                movie = true;
            }
            else if (inside.SequenceEqual("moov"u8) && type.SequenceEqual("trak"u8)) Clear(content, "trak"u8);
            boxes = boxes[(int)size..];
        }
        return movie;
    }

    private static IOException Broken() => new("The file is not a complete MP4 video.");
}
