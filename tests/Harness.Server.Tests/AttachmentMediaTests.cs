using Xunit;

namespace Harness.Server.Tests;

public sealed class AttachmentMediaTests
{
    [Theory]
    [InlineData("image/jpeg", "photo.bin", "image", "image/jpeg", true)]
    [InlineData("video/webm; codecs=vp9", "clip.bin", "video", "video/webm", true)]
    [InlineData("audio/ogg", "voice.bin", "audio", "audio/ogg", true)]
    [InlineData("application/octet-stream", "photo.png", "image", "image/png", true)]
    [InlineData(null, "voice.m4a", "audio", "audio/mp4", true)]
    [InlineData("image/svg+xml", "active.svg", "file", "image/svg+xml", false)]
    [InlineData("application/pdf", "document.pdf", "file", "application/pdf", false)]
    public void ClassificationIsNeutralNormalizedAndPreviewFailsClosed(
        string? declaredType, string fileName, string expectedKind,
        string expectedMediaType, bool expectedPreviewable)
    {
        var (kind, mediaType) = AttachmentMedia.Classify(declaredType, fileName);
        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedMediaType, mediaType);
        Assert.Equal(expectedPreviewable, AttachmentMedia.CanPreview(kind, mediaType));
    }

    [Fact]
    public void UnknownImageFormatsStayTypedButDoNotGainInlineExecution()
    {
        var (kind, mediaType) = AttachmentMedia.Classify("image/heic", "photo.heic");
        Assert.Equal("image", kind);
        Assert.Equal("image/heic", mediaType);
        Assert.False(AttachmentMedia.CanPreview(kind, mediaType));
    }

    [Theory]
    [InlineData("file", "image/png")]
    [InlineData("image", "video/mp4")]
    [InlineData("video", "audio/mpeg")]
    [InlineData("audio", "image/jpeg")]
    public void PreviewRequiresKindAndMediaFamilyToAgree(string kind, string mediaType)
    {
        Assert.False(AttachmentMedia.CanPreview(kind, mediaType));
    }

    [Theory]
    [InlineData("text/plain", true)]
    [InlineData("application/activity+json; charset=utf-8", true)]
    [InlineData("application/xml", true)]
    [InlineData("application/pdf", false)]
    [InlineData("image/png", false)]
    [InlineData(null, false)]
    public void SemanticTextExtractionUsesAnExplicitSafeMediaAllowList(
        string? mediaType, bool expected)
    {
        Assert.Equal(expected, AttachmentIndexProjection.IsExtractableText(mediaType));
    }

    [Fact]
    public void SemanticProjectionIncludesBoundedTextAndNeutralBinaryMetadata()
    {
        var projection = AttachmentIndexProjection.Build("User supplied reference material.",
        [
            new("facts.txt", "file", "text/plain", 31, new string('a', 64),
                System.Text.Encoding.UTF8.GetBytes("Birthday is February 8th.\u0001"), false),
            new("portrait.png", "image", "image/png", 2048, new string('b', 64),
                null, false)
        ]);

        Assert.Contains("Birthday is February 8th. ", projection, StringComparison.Ordinal);
        Assert.Contains("name: portrait.png", projection, StringComparison.Ordinal);
        Assert.Contains("kind: image", projection, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0001", projection, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(projection)
            <= AttachmentIndexProjection.MaxProjectionBytes);
    }

    [Fact]
    public void InvalidUtf8FallsBackToMetadataInsteadOfGuessing()
    {
        var projection = AttachmentIndexProjection.Build("See attachment.",
        [
            new("claimed-text.txt", "file", "text/plain", 2, new string('c', 64),
                [0xC3, 0x28], false)
        ]);

        Assert.Contains("name: claimed-text.txt", projection, StringComparison.Ordinal);
        Assert.DoesNotContain("text:\n", projection, StringComparison.Ordinal);
    }
}
