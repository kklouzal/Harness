using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GeneratedImageSanitizerTests
{
    // ImageMagick-generated 1024x1024 grayscale baseline JPEG, gzip-compressed only
    // to keep this fixture readable. WebP is a real 1024x1024 lossless gray image.
    private const string GzipJpeg = "H4sIAAAAAAAAA+3OOwqAMBCE4VlIEbCJ4H0shICe2sJD+Gi8yZqUamkn/7fdDAzrq59KUx6zzCQrJz80yL+a1cSgUGZb+aKuLt/VNL3TXbG+0j8LAAAAAADwQ75dEuWIlp4QAAA=";
    internal const string LosslessWebp = "UklGRlAAAABXRUJQVlA4TEMAAAAv/8P/AAdQv/rVr/8BgUCyv/kERfQ/4z//+c9//vOf//znP//5z3/+85///Oc///nPf/7zn//85z//+c9//vOf//zfAA==";
    private static readonly byte[] Secret = "private-generation-metadata"u8.ToArray();

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("image/webp")]
    public async Task ImageViewIdentifiesNonPngContentWithoutRelyingOnFileExtension(string mediaType)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-view-format-");
        try
        {
            var bytes = mediaType == "image/jpeg" ? JpegWithoutApp0() : Convert.FromBase64String(LosslessWebp);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "fixture.bin"), bytes);
            var result = await MediaViewTool.ReadAsync("fixture.bin", workspace.FullName, true, true, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Equal($"data:{mediaType};base64,{Convert.ToBase64String(bytes)}", result.Image!.DataUrl);
            Assert.Equal((1024, 1024), GeneratedImageSanitizer.Inspect(bytes, mediaType));
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public void PngDropsEveryNonPixelChunkAndTrailingDataWithoutChangingPixels()
    {
        var original = CreatePng();
        var result = GeneratedImageSanitizer.Sanitize(Image(original, "image/png"));
        Assert.Equal(CreatePng(metadata: false), result.Content);
        Assert.Equal(1024, result.Width);
        Assert.Equal(1024, result.Height);
        Assert.Equal(42, result.Seed);
        Assert.DoesNotContain("private-generation-metadata", Encoding.Latin1.GetString(result.Content));
        Assert.Contains("private-generation-metadata", Encoding.Latin1.GetString(original));
        Assert.Equal(result.Content, GeneratedImageSanitizer.Sanitize(result).Content);
    }

    [Theory]
    [InlineData("tEXt")]
    [InlineData("zTXt")]
    [InlineData("iTXt")]
    [InlineData("eXIf")]
    [InlineData("iCCP")]
    [InlineData("pHYs")]
    [InlineData("tIME")]
    [InlineData("vpAg")]
    public void PngMetadataUsesAnAllowlist(string type)
    {
        var clean = CreatePng(false);
        var source = Concat(clean[..33], PngChunk(type, Secret), clean[33..]);
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(Image(source, "image/png")).Content);
    }

    [Theory]
    [InlineData("acTL")]
    [InlineData("fcTL")]
    [InlineData("fdAT")]
    [InlineData("ABCD")]
    public void PngRejectsAnimationAndUnknownCriticalChunks(string type)
    {
        var clean = CreatePng(false);
        Reject(Concat(clean[..33], PngChunk(type, []), clean[33..]), "image/png");
    }

    [Fact]
    public void PngRejectsCrcCorruptionOversizedChunkMissingEndAndWrongCanvas()
    {
        var source = CreatePng(false);
        var corrupt = source.ToArray(); corrupt[29] ^= 1;
        Reject(corrupt, "image/png");
        corrupt = source.ToArray(); BinaryPrimitives.WriteUInt32BigEndian(corrupt.AsSpan(33), uint.MaxValue);
        Reject(corrupt, "image/png");
        Reject(source[..^12], "image/png");
        Reject(CreatePng(false, 512), "image/png");
    }

    [Fact]
    public void PngPreservesPaletteAndTransparency()
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, 1024);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1024);
        header[8] = 8; header[9] = 3;
        var pixels = CompressedPngRows();
        var clean = Concat(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, PngChunk("IHDR", header),
            PngChunk("PLTE", [0, 0, 0]), PngChunk("tRNS", [0]), PngChunk("IDAT", pixels), PngChunk("IEND", []));
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(Image(clean, "image/png")).Content);
    }

    [Fact]
    public void JpegStripsAllApplicationSegmentsCommentsAndTrailingData()
    {
        var clean = JpegWithoutApp0();
        var segments = Enumerable.Range(0xe0, 16).Select(value => JpegSegment((byte)value, Secret)).ToList();
        segments.Add(JpegSegment(0xfe, Secret));
        var source = Concat(clean[..2], Concat(segments.ToArray()), clean[2..], Secret);
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(Image(source, "image/jpeg")).Content);
    }

    [Fact]
    public void JpegStripsMetadataBetweenProgressiveScansAndPreservesStuffedBytes()
    {
        // Structural fixture: two scans exercise marker framing, not decoder validity.
        var frame = JpegSegment(0xc2, [8, 4, 0, 4, 0, 1, 1, 0x11, 0]);
        var scan = JpegSegment(0xda, [1, 1, 0, 0, 0, 0]);
        var entropy = new byte[] { 12, 0xff, 0, 0xe1, 0xff, 0xd0, 33 };
        var clean = Concat([0xff, 0xd8], frame, scan, entropy, scan, entropy, [0xff, 0xd9]);
        var original = Concat([0xff, 0xd8], frame, scan, entropy, JpegSegment(0xe1, Secret), scan, entropy, [0xff, 0xd9]);
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(Image(original, "image/jpeg")).Content);
    }

    [Fact]
    public void JpegRejectsTruncationUnsupportedFramesAndColorTransforms()
    {
        var source = JpegWithoutApp0();
        Reject(source[..^2], "image/jpeg");
        Reject(Concat(source[..2], [0xff, 0xe1, 0xff, 0xff], source[2..]), "image/jpeg");
        Reject(Concat(source[..2], JpegSegment(0xee, Concat("Adobe"u8.ToArray(), new byte[7])), source[2..]), "image/jpeg");
        var corrupt = source.ToArray();
        var index = corrupt.AsSpan().IndexOf(new byte[] { 0xff, 0xc0 });
        Assert.True(index >= 0);
        corrupt[index + 1] = 0xc3;
        Reject(corrupt, "image/jpeg");
        corrupt = source.ToArray(); corrupt[index + 5] = 2;
        Reject(corrupt, "image/jpeg");
    }

    [Fact]
    public void WebpStripsMetadataFlagsChunksPaddingAndTrailingBytes()
    {
        var pixels = Convert.FromBase64String(LosslessWebp)[12..];
        var header = WebpExtendedHeader(0x2c);
        var source = Webp(header, WebpChunk("ICCP", Secret), pixels,
            WebpChunk("EXIF", Secret), WebpChunk("XMP ", Secret), WebpChunk("abcd", [1, 2, 3]));
        source = Concat(source, Secret);
        var clean = Webp(WebpExtendedHeader(0), pixels);
        var result = GeneratedImageSanitizer.Sanitize(Image(source, "image/webp"));
        Assert.Equal(clean, result.Content);
        Assert.Equal((uint)result.Content.Length - 8, BinaryPrimitives.ReadUInt32LittleEndian(result.Content.AsSpan(4)));
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(result).Content);
    }

    [Fact]
    public void WebpPreservesSimpleLosslessImage()
    {
        var source = Convert.FromBase64String(LosslessWebp);
        Assert.Equal(source, GeneratedImageSanitizer.Sanitize(Image(source, "image/webp")).Content);
    }

    [Fact]
    public void WebpPreservesLossyAlphaAndCanonicalizesPadding()
    {
        // Structural fixture for chunk handling. Real lossless fixture above covers an encoded image.
        var pixels = WebpChunk("VP8 ", [0, 0, 0, 0x9d, 1, 0x2a, 0, 4, 0, 4, 1]);
        var alpha = WebpChunk("ALPH", [1, 1]);
        var clean = Webp(WebpExtendedHeader(0x10), alpha, pixels);
        var source = clean.ToArray(); source[^1] = 123;
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(Image(source, "image/webp")).Content);
    }

    [Theory]
    [InlineData(7, 0x40)]
    [InlineData(7, 0x80)]
    [InlineData(7, 0xc0)]
    [InlineData(9, 0x40)]
    [InlineData(9, 0x80)]
    [InlineData(9, 0xc0)]
    public void WebpRejectsVp8DisplayScaling(int dimensionByte, byte scaling)
    {
        var pixels = new byte[] { 0x10, 0, 0, 0x9d, 1, 0x2a, 0, 4, 0, 4, 1 };
        pixels[dimensionByte] |= scaling;
        Reject(Webp(WebpChunk("VP8 ", pixels)), "image/webp");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(0x21)]
    [InlineData(0x31)]
    [InlineData(0x41)]
    [InlineData(0x81)]
    public void WebpRejectsUnsupportedAlphaHeaders(byte header)
    {
        var pixels = WebpChunk("VP8 ", [0x10, 0, 0, 0x9d, 1, 0x2a, 0, 4, 0, 4, 1]);
        Reject(Webp(WebpExtendedHeader(0x10), WebpChunk("ALPH", [header, 1]), pixels), "image/webp");
    }

    [Fact]
    public void WebpRawAlphaMustHaveExactlyOneBytePerPixel()
    {
        var pixels = WebpChunk("VP8 ", [0x10, 0, 0, 0x9d, 1, 0x2a, 0, 4, 0, 4, 1]);
        var alpha = new byte[1 + 1024 * 1024];
        var clean = Webp(WebpExtendedHeader(0x10), WebpChunk("ALPH", alpha), pixels);
        Assert.Equal(clean, GeneratedImageSanitizer.Sanitize(Image(clean, "image/webp")).Content);
        Reject(Webp(WebpExtendedHeader(0x10), WebpChunk("ALPH", alpha[..^1]), pixels), "image/webp");
        Reject(Webp(WebpExtendedHeader(0x10), WebpChunk("ALPH", Concat(alpha, [1])), pixels), "image/webp");
        Reject(Webp(WebpExtendedHeader(0x10), WebpChunk("ALPH", [1]), pixels), "image/webp");
    }

    [Fact]
    public void WebpInspectionChecksRawAlphaAgainstActualCanvasWithoutRelaxingGenerationSize()
    {
        // Structural 3x2 fixture: the container inspector does not decode VP8.
        var header = WebpChunk("VP8X", [0x10, 0, 0, 0, 2, 0, 0, 1, 0, 0]);
        var pixels = WebpChunk("VP8 ", [0x10, 0, 0, 0x9d, 1, 0x2a, 3, 0, 2, 0, 1]);
        var alpha = new byte[1 + 3 * 2];
        var valid = Webp(header, WebpChunk("ALPH", alpha), pixels);
        Assert.Equal((3, 2), GeneratedImageSanitizer.Inspect(valid, "image/webp"));
        Reject(valid, "image/webp");
        Assert.Throws<IOException>(() => GeneratedImageSanitizer.Inspect(
            Webp(header, WebpChunk("ALPH", alpha[..^1]), pixels), "image/webp"));
        Assert.Throws<IOException>(() => GeneratedImageSanitizer.Inspect(
            Webp(header, WebpChunk("ALPH", Concat(alpha, [1])), pixels), "image/webp"));
        Assert.Throws<IOException>(() => GeneratedImageSanitizer.Inspect(
            Webp(header, WebpChunk("ALPH", new byte[1 + 1024 * 1024]), pixels), "image/webp"));
    }

    [Fact]
    public void WebpRejectsAnimationDuplicatePixelsTruncatedContainersAndWrongDimensions()
    {
        var simple = Convert.FromBase64String(LosslessWebp);
        var pixels = simple[12..];
        Reject(Webp(WebpExtendedHeader(2), pixels), "image/webp");
        Reject(Webp(WebpChunk("ANIM", []), pixels), "image/webp");
        Reject(Webp(pixels, pixels), "image/webp");
        Reject(simple[..^1], "image/webp");
        var corrupt = simple.ToArray(); corrupt[21] = 0;
        Reject(corrupt, "image/webp");
        Reject(Webp(WebpExtendedHeader(0x10), pixels), "image/webp");
    }

    [Fact]
    public void RejectsUnsupportedMismatchedAndOversizedInput()
    {
        Reject([], "image/png");
        Reject(CreatePng(false), "image/jpeg");
        Reject(CreatePng(false), "image/gif");
        Reject(new byte[ProviderImageGenerationContract.MaxImageBytes + 1], "image/png");
    }

    internal static byte[] CreatePng(bool metadata = true, int width = 1024)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1024);
        header[8] = 8; // Grayscale, non-interlaced, filter zero.
        var chunks = new List<byte[]> { new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, PngChunk("IHDR", header) };
        if (metadata) chunks.Add(PngChunk("tEXt", Concat("parameters\0"u8.ToArray(), Secret)));
        chunks.Add(PngChunk("IDAT", CompressedPngRows(patterned: true)));
        if (metadata) chunks.Add(PngChunk("iTXt", Secret));
        chunks.Add(PngChunk("IEND", []));
        if (metadata) chunks.Add(Secret);
        return Concat(chunks.ToArray());
    }

    private static byte[] CompressedPngRows(bool patterned = false)
    {
        var rows = new byte[1025 * 1024];
        // A nonblank synthetic image makes the attachment integration fixture
        // detect accidental blanking as well as metadata leakage. Palette tests
        // still use index zero with their intentionally single-entry palette.
        if (patterned)
            for (var y = 0; y < 1024; y++)
                for (var x = 0; x < 1024; x++)
                    rows[y * 1025 + x + 1] = (byte)((x / 32 + y / 32) % 2 == 0 ? 32 : 224);
        using var buffer = new MemoryStream();
        using (var compressor = new ZLibStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
            compressor.Write(rows);
        return buffer.ToArray();
    }

    private static ProviderGeneratedImage Image(byte[] bytes, string media) => new(bytes, media, 1024, 1024, 42);
    private static void Reject(byte[] bytes, string media) => Assert.Throws<ProviderProtocolException>(() => GeneratedImageSanitizer.Sanitize(Image(bytes, media)));

    internal static byte[] PngChunk(string type, byte[] data)
    {
        var result = new byte[data.Length + 12];
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
        data.CopyTo(result, 8);
        // Independent bitwise CRC oracle; production uses a lookup table.
        var crc = uint.MaxValue;
        foreach (var item in result.AsSpan(4, data.Length + 4))
        {
            crc ^= item;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(result.Length - 4), ~crc);
        return result;
    }

    internal static byte[] JpegWithoutApp0()
    {
        using var input = new MemoryStream(Convert.FromBase64String(GzipJpeg));
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(); gzip.CopyTo(output);
        var image = output.ToArray();
        Assert.Equal(new byte[] { 0xff, 0xe0 }, image[2..4]);
        var length = BinaryPrimitives.ReadUInt16BigEndian(image.AsSpan(4));
        return Concat(image[..2], image[(4 + length)..]);
    }

    private static byte[] JpegSegment(byte marker, byte[] data)
    {
        var result = new byte[data.Length + 4]; result[0] = 0xff; result[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)(data.Length + 2));
        data.CopyTo(result, 4); return result;
    }

    private static byte[] WebpExtendedHeader(byte flags) => WebpChunk("VP8X", [flags, 0, 0, 0, 255, 3, 0, 255, 3, 0]);

    internal static byte[] WebpChunk(string type, byte[] data)
    {
        var result = new byte[8 + data.Length + (data.Length & 1)];
        Encoding.ASCII.GetBytes(type).CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)data.Length);
        data.CopyTo(result, 8); return result;
    }

    internal static byte[] Webp(params byte[][] chunks)
    {
        var result = Concat("RIFF\0\0\0\0WEBP"u8.ToArray(), Concat(chunks));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)result.Length - 8);
        return result;
    }

    private static byte[] Concat(params byte[][] chunks) => chunks.SelectMany(chunk => chunk).ToArray();
}
