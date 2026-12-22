using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Xunit;
using static Harness.Server.Tests.GeneratedImageSanitizerTests;

namespace Harness.Server.Tests;

// What feedback accepts (docs/design/feedback.md section 2), decided by the server alone.
public sealed class FeedbackContractTests
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>A grayscale PNG of the given size with one blank row per line; IHDR may claim other dimensions.</summary>
    internal static byte[] Png(int width = 4, int height = 4, byte[]? extra = null, (uint Width, uint Height)? claimed = null)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, claimed?.Width ?? (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), claimed?.Height ?? (uint)height);
        header[8] = 8;
        using var rows = new MemoryStream();
        using (var compressor = new ZLibStream(rows, CompressionLevel.SmallestSize, leaveOpen: true))
            compressor.Write(new byte[(width + 1) * height]);
        return [.. Signature, .. PngChunk("IHDR", header), .. extra ?? [], .. PngChunk("IDAT", rows.ToArray()), .. PngChunk("IEND", [])];
    }

    private static FeedbackValidationException Refused(Action action) => Assert.Throws<FeedbackValidationException>(action);

    [Fact]
    public void AValidPngIsAcceptedWithItsDimensionsAndWithoutMetadata()
    {
        var withText = Png(7, 3, PngChunk("tEXt", "Author\0someone@example.test"u8.ToArray()));
        var (content, width, height) = FeedbackContract.Screenshot(withText, 0);
        Assert.Equal((7, 3), (width, height));
        Assert.Equal(Png(7, 3), content);
        // The sanitizer's own fixture: metadata before and after the pixels, and bytes after IEND, all dropped.
        Assert.Equal(CreatePng(metadata: false), FeedbackContract.Screenshot(CreatePng(), 0).Content);
    }

    [Fact]
    public void ANonPngIsRefusedByContentWhateverItIsCalled()
    {
        var jpeg = new byte[] { 0xff, 0xd8, 0xff, 0xe0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0 };
        Assert.Equal("screenshot_not_png", Refused(() => FeedbackContract.Screenshot(jpeg, 0)).Code);
        Assert.Equal("screenshot_not_png", Refused(() => FeedbackContract.Screenshot("GIF89a"u8.ToArray(), 2)).Code);
        Assert.Contains("Screenshot 3", Refused(() => FeedbackContract.Screenshot("GIF89a"u8.ToArray(), 2)).Message, StringComparison.Ordinal);
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot([], 0)).Code);
    }

    [Fact]
    public void ATruncatedOrDamagedHeaderIsRefused()
    {
        var png = Png();
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot(png[..20], 0)).Code); // Inside IHDR.
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot(png[..(8 + 25)], 0)).Code); // IHDR only.
        var badCrc = (byte[])png.Clone();
        badCrc[8 + 8 + 13] ^= 0xff; // IHDR's CRC.
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot(badCrc, 0)).Code);
        var badDepth = (byte[])png.Clone();
        badDepth[8 + 8 + 8] = 3; // Bit depth 3 is not a PNG depth; the CRC is now wrong too.
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot(badDepth, 0)).Code);
        // Pixels before the header.
        var noHeader = (byte[])[.. Signature, .. PngChunk("IDAT", [0]), .. PngChunk("IEND", [])];
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot(noHeader, 0)).Code);
        // An animated PNG is not a screenshot.
        var animated = Png(extra: PngChunk("acTL", new byte[8]));
        Assert.Equal("invalid_screenshot", Refused(() => FeedbackContract.Screenshot(animated, 0)).Code);
    }

    [Fact]
    public void DimensionsBeyondTheBoundAreRefusedBeforeAnyPixelIsRead()
    {
        Assert.Equal("screenshot_dimensions", Refused(() => FeedbackContract.Screenshot(Png(claimed: (16_385, 1)), 0)).Code);
        Assert.Equal("screenshot_dimensions", Refused(() => FeedbackContract.Screenshot(Png(claimed: (16_384, 16_384)), 0)).Code);
        Assert.Equal("screenshot_dimensions", Refused(() => FeedbackContract.Screenshot(Png(claimed: (0, 4)), 0)).Code);
    }

    [Fact]
    public void FileSizeCountAndTotalAreBounded()
    {
        var limit = FeedbackContract.MaximumScreenshotBytes;
        // A valid PNG padded with an ancillary chunk to exactly the limit passes; one byte more is refused.
        byte[] Padded(int size) => Png(extra: PngChunk("tEXt", new byte[size - Png().Length - 12]));
        Assert.Equal(Png(), FeedbackContract.Screenshot(Padded(limit), 0).Content);
        Assert.Equal("screenshot_too_large", Refused(() => FeedbackContract.Screenshot(Padded(limit + 1), 0)).Code);

        FeedbackContract.ScreenshotSet(Enumerable.Repeat((long)limit, 16).ToArray());
        Assert.Equal("too_many_screenshots", Refused(() => FeedbackContract.ScreenshotSet(Enumerable.Repeat(1L, 17).ToArray())).Code);
        Assert.Equal("screenshots_too_large", Refused(() => FeedbackContract.ScreenshotSet([.. Enumerable.Repeat((long)limit, 15), limit + 1L])).Code);
        Assert.Equal(16, FeedbackContract.MaximumScreenshots);
        Assert.Equal(16L * 1024 * 1024, FeedbackContract.MaximumTotalScreenshotBytes);
    }

    [Fact]
    public void CategoryAndBodyAreValidated()
    {
        Assert.Equal(["bug", "enhancement", "other"], FeedbackContract.Categories);
        Assert.Equal("bug", FeedbackContract.Category("bug"));
        foreach (var value in new[] { null, "", "Bug", "question", "bug " })
            Assert.Equal("invalid_category", Refused(() => FeedbackContract.Category(value)).Code);
        Assert.Equal("It crashes.", FeedbackContract.Body("  \n It crashes.\t\n"));
        Assert.Equal("body_required", Refused(() => FeedbackContract.Body(" \n\t ")).Code);
        Assert.Equal("body_required", Refused(() => FeedbackContract.Body(null)).Code);
        Assert.Equal(20_000, FeedbackContract.Body(" " + new string('a', 20_000) + " ").Length);
        Assert.Equal("body_too_long", Refused(() => FeedbackContract.Body(new string('a', 20_001))).Code);
        Assert.Equal("invalid_body", Refused(() => FeedbackContract.Body("a\0b")).Code);
        Assert.Null(FeedbackContract.AdminNote("   "));
        Assert.Equal("note_too_long", Refused(() => FeedbackContract.AdminNote(new string('n', 4_001))).Code);
        Assert.Equal("invalid_state", Refused(() => FeedbackContract.ReviewState("new")).Code);
        Assert.Equal("ready", FeedbackContract.ReviewState("ready"));
        Assert.Equal("invalid_status", Refused(() => FeedbackContract.TopicStatus("duplicate")).Code);
        Assert.Equal("direction_required", Refused(() => FeedbackContract.RequiredText(" ", 10, "direction", "direction", "direction")).Code);
        Assert.Equal("message_too_long", Refused(() => FeedbackContract.RequiredText(new string('m', 11), 10, "text", "message", "message")).Code);
        Assert.Null(FeedbackContract.OptionalText("  ", 10, "reason", "reason", "reason"));
    }

    [Fact]
    public void TheContextKeepsOnlyKnownBoundedFieldsAndGainsTheServerVersion()
    {
        var stored = FeedbackContract.Context("""
            {"route":"#/settings","view":"settings","userAgent":"Mozilla/5.0","viewport":{"width":1400,"height":1000},
             "devicePixelRatio":1.5,"timestamp":"2026-11-09T12:00:00.000+01:00","theme":"dark"}
            """, " b298879608a3 ");
        using var document = JsonDocument.Parse(stored!);
        var root = document.RootElement;
        Assert.Equal("#/settings", root.GetProperty("route").GetString());
        Assert.Equal(1400, root.GetProperty("viewport").GetProperty("width").GetInt32());
        Assert.Equal("2026-11-09T11:00:00.0000000+00:00", root.GetProperty("timestamp").GetString());
        Assert.Equal("b298879608a3", root.GetProperty("harnessVersion").GetString());
        Assert.Null(FeedbackContract.Context(null, "b298879608a3"));
        Assert.Null(FeedbackContract.Context("", null));
        Assert.False(JsonDocument.Parse(FeedbackContract.Context("{}", null)!).RootElement.TryGetProperty("harnessVersion", out _));

        foreach (var invalid in new[]
        {
            "[]", "{", """{"cookie":"x"}""", """{"route":5}""", """{"route":"a\u0007"}""", """{"viewport":{"width":1}}""",
            """{"viewport":{"width":-1,"height":1}}""", """{"devicePixelRatio":0}""", """{"timestamp":"yesterday"}""",
            """{"harnessVersion":"forged"}""", "{\"userAgent\":\"" + new string('u', 513) + "\"}",
            "{\"route\":\"" + new string('r', 5000) + "\"}",
            // Valid JSON a database text or a JSON object cannot hold.
            """{"route":"a","route":"b"}""", """{"viewport":{"width":1,"width":1}}""", """{"route":"\ud800"}""", """{"\ud800":"a"}""",
        })
            Assert.Equal("invalid_context", Refused(() => FeedbackContract.Context(invalid, null)).Code);
    }
}
