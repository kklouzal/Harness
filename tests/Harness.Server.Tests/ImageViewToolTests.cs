using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ImageViewToolTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"path\":42}")]
    [InlineData("{\"path\":\"x\",\"detail\":\"high\"}")]
    [InlineData("{\"path\":\"x\",\"path\":\"y\"}")]
    public void RejectsInvalidArguments(string json) =>
        Assert.False(ImageViewTool.TryParseArguments(json, out _, out _));

    [Fact]
    public void ToolIsDiscoverableWithOneRequiredPath()
    {
        Assert.Single(HarnessToolCatalog.All, tool => tool.Name == "image_view");
        Assert.True(ImageViewTool.TryParseArguments("{\"path\":\"outbox/image.png\"}", out var path, out _));
        Assert.Equal("outbox/image.png", path);
        Assert.Equal("path", Assert.Single(ImageViewTool.ToolDefinition.InputSchema.GetProperty("required").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task ReadReturnsPixelsSeparatelyFromSmallReplayReceiptAndDoesNotPublish()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-image-view-");
        try
        {
            var bytes = GeneratedImageSanitizerTests.CreatePng(false, 512);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "fixture.png"), bytes);
            var result = await ImageViewTool.ReadAsync("fixture.png", workspace.FullName, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(bytes), result.Image!.DataUrl);
            Assert.DoesNotContain("base64", result.Content);
            using var receipt = JsonDocument.Parse(result.Content);
            Assert.Equal(512, receipt.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(1024, receipt.RootElement.GetProperty("height").GetInt32());
            Assert.Contains("not durable Harness history", receipt.RootElement.GetProperty("retention").GetString());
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
            await Assert.ThrowsAsync<IOException>(() => ImageViewTool.ReadAsync("bad.png", workspace.FullName, CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => ImageViewTool.ReadAsync("../outside.png", workspace.FullName, CancellationToken.None));
            File.CreateSymbolicLink(Path.Combine(workspace.FullName, "link.png"), "bad.png");
            await Assert.ThrowsAnyAsync<IOException>(() => ImageViewTool.ReadAsync("link.png", workspace.FullName, CancellationToken.None));
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "large.png"), new byte[ImageViewTool.MaxBytes + 1]);
            await Assert.ThrowsAsync<IOException>(() => ImageViewTool.ReadAsync("large.png", workspace.FullName, CancellationToken.None));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageViewTool.ReadAsync("bad.png", workspace.FullName, new CancellationToken(true)));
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
        var bytes = Enumerable.Repeat((byte)251, ImageViewTool.MaxBytes).ToArray();
        var image = new HarnessImageInput("data:image/png;base64," + Convert.ToBase64String(bytes));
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
