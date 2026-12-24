using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>What the image tools read from a workspace picture without decoding it, and the masks they draw.</summary>
public sealed class SourceImageTests
{
    private static readonly byte[] Png = ImageArea.Mask(300, 200, [new(0, 0, 100, 100)]);

    // An EXIF block with an unrelated tag before the orientation.
    private static byte[] Exif(bool little, ushort orientation)
    {
        var tiff = new byte[38];
        (little ? "II*\0"u8 : "MM\0*"u8).CopyTo(tiff);
        Write32(4, 8);
        Write16(8, 2);
        Write16(10, 271);
        Write16(22, 274);
        Write16(24, 3);
        Write32(26, 1);
        Write16(30, orientation);
        return tiff;

        void Write16(int offset, ushort value)
        {
            if (little) BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(offset), value);
            else BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(offset), value);
        }
        void Write32(int offset, uint value)
        {
            if (little) BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(offset), value);
            else BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(offset), value);
        }
    }

    private static byte[] PngWith(byte[] exif)
    {
        using var output = new MemoryStream();
        output.Write(Png.AsSpan(0, 33)); // Signature and IHDR.
        GeneratedImageSanitizer.WritePngChunk(output, "eXIf"u8, exif);
        output.Write(Png.AsSpan(33));
        return output.ToArray();
    }

    [Theory]
    [InlineData(true, 1, 300, 200)]
    [InlineData(true, 3, 300, 200)]
    [InlineData(true, 6, 200, 300)]
    [InlineData(false, 5, 200, 300)]
    [InlineData(false, 8, 200, 300)]
    [InlineData(false, 9, 300, 200)]
    public void APictureLyingOnItsSideIsAsWideAsItIsShown(bool little, ushort orientation, int width, int height)
    {
        var png = PngWith(Exif(little, orientation));
        var image = SourceImage.Read(png, "source_image");
        Assert.Equal((width, height), (image.Width, image.Height));
        Assert.Same(png, image.Content);

        // The fixtures are square, and nothing here decodes pixels: a header with another height makes a landscape picture.
        var jpeg = GeneratedImageSanitizerTests.JpegWithoutApp0();
        var frame = jpeg.AsSpan().IndexOf([(byte)0xff, (byte)0xc0]);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 5), 200);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 7), 300);
        byte[] payload = [.. "Exif\0\0"u8, .. Exif(little, orientation)];
        byte[] segment = [0xff, 0xe1, 0, (byte)(payload.Length + 2), .. payload];
        var photo = SourceImage.Read([.. jpeg.AsSpan(0, 2), .. segment, .. jpeg.AsSpan(2)], "source_image");
        Assert.Equal((width, height), (photo.Width, photo.Height));

        var pixels = Convert.FromBase64String(GeneratedImageSanitizerTests.LosslessWebp)[12..];
        var bits = BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(9)) & 0xf0000000 | 199 << 14 | 299;
        BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(9), bits);
        var webp = SourceImage.Read(GeneratedImageSanitizerTests.Webp(
            GeneratedImageSanitizerTests.WebpChunk("VP8X", [8, 0, 0, 0, 299 & 255, 299 >> 8, 0, 199, 0, 0]), pixels,
            GeneratedImageSanitizerTests.WebpChunk("EXIF", Exif(little, orientation))), "source_image");
        Assert.Equal((width, height), (webp.Width, webp.Height));
    }

    [Fact]
    public void ABrokenOrientationIsIgnored()
    {
        var exif = Exif(true, 6);
        foreach (var damaged in new[] { [], exif[..7], exif[..12], [.. "XX"u8, .. exif[2..]], Pointing(uint.MaxValue), Pointing(36) })
        {
            var image = SourceImage.Read(PngWith(damaged), "source_image");
            Assert.Equal((300, 200), (image.Width, image.Height));
        }

        byte[] Pointing(uint directory)
        {
            var moved = exif.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(moved.AsSpan(4), directory);
            return moved;
        }
    }

    [Fact]
    public void OtherFilesAndTooLargePicturesAreRefusedByName()
    {
        Assert.Equal("mask_image must be a PNG, JPEG or WebP image.",
            Assert.Throws<IOException>(() => SourceImage.Read("no picture"u8.ToArray(), "mask_image")).Message);
        Assert.StartsWith("source_image: Image dimensions must be at most", Assert.Throws<IOException>(() =>
            SourceImage.Read(ImageArea.Mask(8200, 10, []), "source_image")).Message, StringComparison.Ordinal);
        Assert.StartsWith("source_image: ", Assert.Throws<IOException>(() =>
            SourceImage.Read(Png[..40], "source_image")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMaskIsWhiteExactlyWhereItsAreasLie()
    {
        // 12.5 % of 20 is 2.5: a pixel an area only touches belongs to it, and the smallest area is one pixel.
        var pixels = Pixels(ImageArea.Mask(20, 10, [new(0, 0, 12.5, 20), new(50, 50, 100, 100), new(99.99, 0, 100, 0.01)]), 20, 10);
        for (var y = 0; y < 10; y++)
            for (var x = 0; x < 20; x++)
                Assert.Equal(x < 3 && y < 2 || x >= 10 && y >= 5 || x == 19 && y == 0 ? 255 : 0, pixels[y * 20 + x]);
    }

    private static byte[] Pixels(byte[] png, int width, int height)
    {
        Assert.Equal((width, height), GeneratedImageSanitizer.Inspect(png, "image/png"));
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(33));
        using var rows = new ZLibStream(new MemoryStream(png, 41, length), CompressionMode.Decompress);
        var pixels = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, rows.ReadByte());
            rows.ReadExactly(pixels, y * width, width);
        }
        Assert.Equal(-1, rows.ReadByte());
        return pixels;
    }
}
