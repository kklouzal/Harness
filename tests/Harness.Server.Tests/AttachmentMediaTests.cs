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

    [Theory]
    [InlineData(new byte[] { 0xFF })]
    [InlineData(new byte[] { 0xC0 })]
    [InlineData(new byte[] { 0x80 })]
    [InlineData(new byte[] { 0xE0, 0x80 })]
    [InlineData(new byte[] { 0xED, 0xA0 })]
    public void TruncatedPrefixDoesNotTreatInvalidBytesAsAnIncompleteRune(byte[] invalidTail)
    {
        var prefix = System.Text.Encoding.UTF8.GetBytes("valid-prefix").Concat(invalidTail).ToArray();
        var projection = AttachmentIndexProjection.Build("See attachment.",
            [new("invalid.txt", "file", "text/plain", prefix.Length + 1, new string('c', 64), prefix, true)]);
        Assert.Contains("name: invalid.txt", projection, StringComparison.Ordinal);
        Assert.DoesNotContain("text:\n", projection, StringComparison.Ordinal);
        Assert.DoesNotContain("valid-prefix", projection, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new byte[] { 0xC3 })]
    [InlineData(new byte[] { 0xE2, 0x82 })]
    [InlineData(new byte[] { 0xF0, 0x9F, 0x98 })]
    public void TruncatedPrefixPreservesTextBeforeAGenuinelyIncompleteRune(byte[] incompleteTail)
    {
        var prefix = System.Text.Encoding.UTF8.GetBytes("valid-prefix").Concat(incompleteTail).ToArray();
        var projection = AttachmentIndexProjection.Build("See attachment.",
            [new("partial.txt", "file", "text/plain", prefix.Length + 1, new string('c', 64), prefix, true)]);
        Assert.Contains("text:\nvalid-prefix" + AttachmentIndexProjection.TruncationMarker,
            projection, StringComparison.Ordinal);
    }

    [Fact]
    public void APerAttachmentBoundCutsEachTextAtItsBoundOnAScalarBoundary()
    {
        // DreamSizing.AttachmentTextBytes: each attachment keeps at most the bound, the cut ends with the marker, and a
        // text within the bound is unchanged.
        var cut = "ab😀" + new string('x', 100);
        var projection = AttachmentIndexProjection.Build("Files.",
        [
            new("cut.txt", "file", "text/plain", cut.Length, new string('a', 64), System.Text.Encoding.UTF8.GetBytes(cut), false),
            new("whole.txt", "file", "text/plain", 3, new string('b', 64), System.Text.Encoding.UTF8.GetBytes("xyz"), false)
        ], maxTextBytesPerAttachment: 5);

        Assert.Contains("text:\nab" + AttachmentIndexProjection.TruncationMarker + "\n- name: whole.txt", projection, StringComparison.Ordinal);
        Assert.EndsWith("text:\nxyz", projection, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void SemanticTextBudgetTruncatesOnlyAtUnicodeScalarBoundaries(int remainingBytes)
    {
        var first = new string('a', AttachmentIndexProjection.MaxTextBytesPerAttachment - remainingBytes);
        var second = new string('b', AttachmentIndexProjection.MaxTextBytesPerAttachment);
        var projection = AttachmentIndexProjection.Build("Reference files.",
        [
            new("first.txt", "file", "text/plain", first.Length, new string('a', 64),
                System.Text.Encoding.UTF8.GetBytes(first), false),
            new("second.txt", "file", "text/plain", second.Length, new string('b', 64),
                System.Text.Encoding.UTF8.GetBytes(second), false),
            new("third.txt", "file", "text/plain", 5, new string('c', 64),
                System.Text.Encoding.UTF8.GetBytes("😀z"), false)
        ]);

        var expected = remainingBytes >= 4 ? "😀" : "";
        expected += remainingBytes == 5 ? "z" : AttachmentIndexProjection.TruncationMarker;
        Assert.EndsWith("  text:\n" + expected, projection, StringComparison.Ordinal);
        Assert.True(new System.Text.UTF8Encoding(false, true).GetByteCount(projection)
            <= AttachmentIndexProjection.MaxProjectionBytes);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("outbox")]
    public void WorkspaceDeletionAcceptsConfiguredRootSymlink(string managedDirectory)
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "harness-attachment-links", Guid.NewGuid().ToString("N"));
        var realRoot = Path.Combine(testRoot, "real-root");
        var linkedRoot = Path.Combine(testRoot, "linked-root");
        var agentId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var relativePath = Path.Combine(
            managedDirectory, attachmentId.ToString("D"), "notes.txt");
        var destination = Path.Combine(realRoot, agentId.ToString("D"), relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "temporary attachment");
        Directory.CreateSymbolicLink(linkedRoot, realRoot);

        try
        {
            Assert.True(WorkspaceFileSystem.TryDeleteFileAndEmptyParent(
                relativePath, Path.Combine(linkedRoot, agentId.ToString("D"))));
            Assert.False(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("notes.txt", true)]
    [InlineData("../notes.txt", false)]
    [InlineData("folder/notes.txt", false)]
    [InlineData("C:\\fakepath\\notes.txt", false)]
    public void AttachmentFileNamesRejectPathComponents(string input, bool expected)
    {
        Assert.Equal(expected, AttachmentEndpoints.TryFileName(input, out var result));
        if (expected) Assert.Equal(input, result);
    }

    [Fact]
    public void WorkspaceDeletionRejectsSymlinkedAgentDirectory()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "harness-attachment-agent-links", Guid.NewGuid().ToString("N"));
        var agentTarget = Path.Combine(testRoot, "agent-target");
        var workspaceRoot = Path.Combine(testRoot, "workspaces");
        var agentId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var relativePath = Path.Combine("inbox", attachmentId.ToString("D"), "notes.txt");
        var destination = Path.Combine(agentTarget, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.CreateDirectory(workspaceRoot);
        File.WriteAllText(destination, "must remain");
        Directory.CreateSymbolicLink(Path.Combine(workspaceRoot, agentId.ToString("D")), agentTarget);

        try
        {
            Assert.False(WorkspaceFileSystem.TryDeleteFileAndEmptyParent(
                relativePath, Path.Combine(workspaceRoot, agentId.ToString("D"))));
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedCopyCreationRejectsSymlinkedInboxDirectory()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(), "harness-attachment-write-links", Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(testRoot, "workspace");
        var outside = Path.Combine(testRoot, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(workspace, "inbox"), outside);
        var relativePath = Path.Combine("inbox", Guid.NewGuid().ToString("D"), "notes.txt");

        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => WorkspaceFileSystem.CreateNewFileAsync(
                relativePath, workspace, "private"u8.ToArray(), CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedCopyRollbackUsesTheOriginallyOpenedDirectory()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(), "harness-attachment-write-race", Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(testRoot, "workspace");
        var attachmentId = Guid.NewGuid().ToString("D");
        var relativePath = Path.Combine("inbox", attachmentId, "notes.txt");
        var originalDirectory = Path.Combine(workspace, "inbox", attachmentId);
        var movedDirectory = Path.Combine(workspace, "inbox", attachmentId + "-moved");
        Directory.CreateDirectory(workspace);

        try
        {
            using var createdFile = await WorkspaceFileSystem.CreateNewFileAsync(
                relativePath, workspace, "private"u8.ToArray(), CancellationToken.None);
            Directory.Move(originalDirectory, movedDirectory);
            Directory.CreateDirectory(originalDirectory);
            await File.WriteAllTextAsync(Path.Combine(originalDirectory, "notes.txt"), "decoy");

            createdFile.Dispose();

            Assert.False(File.Exists(Path.Combine(movedDirectory, "notes.txt")));
            Assert.Equal("decoy", await File.ReadAllTextAsync(
                Path.Combine(originalDirectory, "notes.txt")));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }
}
