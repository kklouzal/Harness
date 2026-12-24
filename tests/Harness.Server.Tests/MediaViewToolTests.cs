using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MediaViewToolTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"path\":42}")]
    [InlineData("{\"path\":\"x\",\"detail\":\"high\"}")]
    [InlineData("{\"path\":\"x\",\"path\":\"y\"}")]
    public void RejectsInvalidArguments(string json) =>
        Assert.False(MediaViewTool.TryParseArguments(json, out _, out _));

    [Theory]
    [InlineData("{\"path\":[\"a.png\",\"b.png\"]}", "one media_view call per file")]
    [InlineData("{\"file\":\"a.png\"}", "accepts only 'path'")]
    public void RejectedArgumentsSayHowToCallMediaView(string json, string expected)
    {
        Assert.False(MediaViewTool.TryParseArguments(json, out var path, out var error));
        Assert.Null(path);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void DeclaredAliasMapsTheReceiptFieldNameToTheAdvertisedPath()
    {
        var properties = MediaViewTool.ToolDefinition.InputSchema.GetProperty("properties");
        foreach (var (alias, canonical) in MediaViewTool.ArgumentAliases)
        {
            Assert.False(properties.TryGetProperty(alias, out _));
            Assert.True(properties.TryGetProperty(canonical, out _));
        }
        Assert.Equal("path", MediaViewTool.ArgumentAliases["workspace_path"]);
    }

    [Theory]
    [InlineData("shots/missing.png")]
    [InlineData("no-such-dir/shot.png")]
    public async Task MissingFilesNameThePathAndHowToFindIt(string path)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-media-missing-");
        try
        {
            Directory.CreateDirectory(Path.Combine(workspace.FullName, "shots"));
            var missing = await Assert.ThrowsAsync<IOException>(() =>
                MediaViewTool.ReadAsync(path, workspace.FullName, true, true, CancellationToken.None));
            Assert.Contains($"no file at workspace path '{path}'", missing.Message, StringComparison.Ordinal);
            Assert.Contains("file_list", missing.Message, StringComparison.Ordinal);
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public void ToolIsDiscoverableWithOneRequiredPath()
    {
        Assert.Single(HarnessToolCatalog.All, tool => tool.Name == "media_view");
        Assert.DoesNotContain(HarnessToolCatalog.All, tool => tool.Name is "image_view" or "video_view");
        Assert.True(MediaViewTool.TryParseArguments("{\"path\":\"outbox/image.png\"}", out var path, out _));
        Assert.Equal("outbox/image.png", path);
        Assert.Equal("path", Assert.Single(MediaViewTool.ToolDefinition.InputSchema.GetProperty("required").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentSelectsCorrectRouteDespiteMisleadingExtension(bool video)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-media-route-");
        try
        {
            var path = video ? "misnamed.png" : "misnamed.mp4";
            var bytes = video ? MediaViewVideoTests.ClipBytes("mp4") : GeneratedImageSanitizerTests.CreatePng(false, 512);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, path), bytes);
            var result = await MediaViewTool.ReadAsync(path, workspace.FullName, !video, video, CancellationToken.None);
            Assert.Equal(video, result.Video is not null);
            Assert.Equal(!video, result.Image is not null);
            Assert.EndsWith(Convert.ToBase64String(bytes), video ? result.Video!.DataUrl : result.Image!.DataUrl);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(workspace.FullName, path)));
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public async Task CapabilityGateAvoidsFullReadAndVideoProbeOnImageOnlyProvider()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-media-gate-");
        try
        {
            // Recognizable but incomplete MP4 with a sparse, oversized body. A
            // modality rejection (not a size/probe failure) proves early gating.
            await using (var file = File.Create(Path.Combine(workspace.FullName, "clip.png")))
            {
                await file.WriteAsync(MediaViewVideoTests.ClipBytes("mp4").AsMemory(0, 12));
                file.SetLength(MediaViewTool.MaxBytes + 1L);
            }
            var rejected = await Assert.ThrowsAsync<MediaRefusalException>(() =>
                MediaViewTool.ReadAsync("clip.png", workspace.FullName, true, false, CancellationToken.None));
            Assert.Equal(NodeErrors.ModelLacksModality, rejected.Code);
            Assert.Contains("accepts no video input", rejected.Message);
            Assert.Contains("Nothing was sent", rejected.Message);
            var bounded = await Assert.ThrowsAsync<IOException>(() =>
                MediaViewTool.ReadAsync("clip.png", workspace.FullName, true, true, CancellationToken.None));
            Assert.Contains("byte limit", bounded.Message);
            var unavailable = await Assert.ThrowsAsync<MediaRefusalException>(() =>
                MediaViewTool.ReadAsync("absent", workspace.FullName, false, false, CancellationToken.None));
            Assert.Contains("Nothing was read or sent", unavailable.Message);
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public async Task SnapshotReaderBoundsGrowthAndUsesValidatedLengthForAllocation()
    {
        await using var changingLength = new GrowingLengthStream([1, 2, 3], initialLength: 3);
        Assert.Equal(new byte[] { 1, 2, 3 },
            await AssistantAttachmentService.ReadFileBytesAsync(changingLength, CancellationToken.None, 3));
        await using var growingContent = new GrowingLengthStream([1, 2, 3, 4], initialLength: 3);
        await Assert.ThrowsAsync<IOException>(() =>
            AssistantAttachmentService.ReadFileBytesAsync(growingContent, CancellationToken.None, 3));
        // The read fills an array of the validated length; growth past it still continues within the bound,
        // a file that shrank returns what it held, and the read starts at the stream's current position.
        await using var grownWithinBound = new GrowingLengthStream([1, 2, 3, 4], initialLength: 3);
        Assert.Equal(new byte[] { 1, 2, 3, 4 },
            await AssistantAttachmentService.ReadFileBytesAsync(grownWithinBound, CancellationToken.None, 4));
        await using var shrunk = new GrowingLengthStream([1, 2], initialLength: 5);
        Assert.Equal(new byte[] { 1, 2 },
            await AssistantAttachmentService.ReadFileBytesAsync(shrunk, CancellationToken.None, 8));
        await using var positioned = new MemoryStream([9, 1, 2, 3]) { Position = 1 };
        Assert.Equal(new byte[] { 1, 2, 3 },
            await AssistantAttachmentService.ReadFileBytesAsync(positioned, CancellationToken.None, 4));
    }

    private sealed class GrowingLengthStream(byte[] bytes, long initialLength) : MemoryStream(bytes)
    {
        private bool _lengthRead;
        public override long Length
        {
            get
            {
                if (_lengthRead) return long.MaxValue;
                _lengthRead = true;
                return initialLength;
            }
        }
    }

    [Fact]
    public async Task AbsolutePathsFollowTheSharedWorkspacePolicy()
    {
        var root = Directory.CreateTempSubdirectory("harness-media-absolute-");
        var workspace = Directory.CreateDirectory(Path.Combine(root.FullName, "8e2b4492"));
        try
        {
            Directory.CreateDirectory(Path.Combine(workspace.FullName, "shots"));
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "shots", "a.png"),
                GeneratedImageSanitizerTests.CreatePng(false, 64));
            Assert.True(MediaViewTool.TryParseArguments("{\"path\":\"/workspaces/8e2b4492/shots/a.png\"}", out var execPath, out _));

            foreach (var absolute in new[] { execPath!, Path.Combine(workspace.FullName, "shots", "a.png") })
            {
                var result = await MediaViewTool.ReadAsync(absolute, workspace.FullName, true, true, CancellationToken.None);
                using var receipt = JsonDocument.Parse(result.Content);
                Assert.Equal("shots/a.png", receipt.RootElement.GetProperty("workspace_path").GetString());
                Assert.Contains("workspace-relative path 'shots/a.png'", receipt.RootElement.GetProperty("note").GetString());
            }
            foreach (var outside in new[] { "/workspaces/8e2b4492x/shots/a.png", "/workspaces/8e2b4492/../other/a.png", "/tmp/a.png" })
            {
                var error = await Assert.ThrowsAsync<IOException>(() =>
                    MediaViewTool.ReadAsync(outside, workspace.FullName, true, true, CancellationToken.None));
                Assert.Contains("relative to the workspace root", error.Message, StringComparison.Ordinal);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ReadReturnsPixelsSeparatelyFromSmallReplayReceiptAndDoesNotPublish()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-image-view-");
        try
        {
            var bytes = GeneratedImageSanitizerTests.CreatePng(false, 512);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "fixture.png"), bytes);
            var result = await MediaViewTool.ReadAsync("fixture.png", workspace.FullName, true, true, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(bytes), result.Image!.DataUrl);
            Assert.DoesNotContain("base64", result.Content);
            using var receipt = JsonDocument.Parse(result.Content);
            Assert.Equal(512, receipt.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(1024, receipt.RootElement.GetProperty("height").GetInt32());
            Assert.Contains("not replayed to the model", receipt.RootElement.GetProperty("retention").GetString());
            Assert.False(receipt.RootElement.TryGetProperty("attachment_id", out _));
            Assert.Single(workspace.GetFiles());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(workspace.FullName, "fixture.png")));
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public async Task RejectsEscapeLinksOversizedAndMalformedFiles()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-image-view-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "bad.png"), [1, 2, 3]);
            await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadAsync("bad.png", workspace.FullName, true, true, CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => MediaViewTool.ReadAsync("../outside.png", workspace.FullName, true, true, CancellationToken.None));
            File.CreateSymbolicLink(Path.Combine(workspace.FullName, "link.png"), "bad.png");
            await Assert.ThrowsAnyAsync<IOException>(() => MediaViewTool.ReadAsync("link.png", workspace.FullName, true, true, CancellationToken.None));
            await using (var large = File.Create(Path.Combine(workspace.FullName, "large.png")))
            {
                await large.WriteAsync(GeneratedImageSanitizerTests.CreatePng(false, 512).AsMemory(0, 12));
                large.SetLength(MediaViewTool.MaxBytes + 1L);
            }
            var oversized = await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadAsync("large.png", workspace.FullName, true, true, CancellationToken.None));
            Assert.Contains("byte limit", oversized.Message);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaViewTool.ReadAsync("bad.png", workspace.FullName, true, true, new CancellationToken(true)));
        }
        finally { workspace.Delete(true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8193)]
    public void RejectsInvalidDimensions(int width) =>
        Assert.Throws<IOException>(() => GeneratedImageSanitizer.Inspect(GeneratedImageSanitizerTests.CreatePng(false, width), "image/png"));

    [Fact]
    public void CodexWirePayloadUsesImageItemNotTextAndFitsFrameBound()
    {
        const string prefix = "data:image/png;base64,";
        var encodedAllowance = HarnessProviderLimits.MaxMediaInputBytes;
        var rawBytes = (encodedAllowance - prefix.Length) / 4 * 3;
        Assert.InRange(rawBytes, 1, MediaViewTool.MaxBytes);
        var bytes = Enumerable.Repeat((byte)251, rawBytes).ToArray();
        var image = new HarnessImageInput("data:image/png;base64," + Convert.ToBase64String(bytes));
        new MediaViewBudget().Reserve(new HarnessToolResult("receipt", true, Image: image));
        var items = CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromResult(new("receipt", true, Image: image));
        var wire = JsonSerializer.SerializeToUtf8Bytes(new CodexAppServerProtocol.DynamicToolCallResponse(items, true),
            CodexAppServerConnection.ImageJsonOptions);
        Assert.True(wire.Length < CodexAppServerClient.MaxImageMessageBytes);
        using var document = JsonDocument.Parse(wire);
        var item = document.RootElement.GetProperty("contentItems")[1];
        Assert.Equal("inputImage", item.GetProperty("type").GetString());
        Assert.Equal(image.DataUrl, item.GetProperty("imageUrl").GetString());
        Assert.False(item.TryGetProperty("text", out _));
    }

    [Fact]
    public void LargeImageEchoDoesNotExpandQueueBudgets()
    {
        var data = new string('a', 2 * 1024 * 1024);
        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            method = "item/completed",
            @params = new
            {
                threadId = "thread",
                turnId = "turn",
                item = new
                {
                    id = "call",
                    type = "dynamicToolCall",
                    status = "completed",
                    contentItems = new[] { new { type = "inputImage", imageUrl = data } }
                }
            }
        });
        var bounded = CodexAppServerConnection.BoundImageEcho(frame);
        Assert.True(bounded.Length < 1024);
        using var parsed = JsonDocument.Parse(bounded);
        Assert.Equal("call", parsed.RootElement.GetProperty("params").GetProperty("item").GetProperty("id").GetString());
        Assert.Throws<CodexAppServerProtocolException>(() => CodexAppServerConnection.BoundImageEcho(
            JsonSerializer.SerializeToUtf8Bytes(new { method = "other", @params = new { text = data } })));
    }
}
