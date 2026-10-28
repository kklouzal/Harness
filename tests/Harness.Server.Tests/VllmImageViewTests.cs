using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VllmImageViewTests
{
    internal static List<HarnessMessage> Messages(HarnessImageInput? image = null) =>
    [
        HarnessMessage.User("Inspect the image."),
        HarnessMessage.Assistant(null, [new("view", "media_view", "{\"path\":\"fixture.png\"}"), new("other", "file_list", "{}")]),
        HarnessMessage.ToolResult("view", "visual receipt", image ?? new("data:image/png;base64," + Convert.ToBase64String(GeneratedImageSanitizerTests.CreatePng(false)))),
        HarnessMessage.ToolResult("other", "file list")
    ];

    [Fact]
    public void VisualEvidenceFollowsAllSiblingResultsAndCountingMatchesChatProjection()
    {
        var messages = Messages();
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("qwen", messages, true, 64));
        using var count = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("qwen", messages, "auto"));
        var projected = chat.RootElement.GetProperty("messages");
        Assert.Equal(projected.GetRawText(), count.RootElement.GetProperty("messages").GetRawText());
        Assert.Equal(5, projected.GetArrayLength());
        Assert.Equal("tool", projected[2].GetProperty("role").GetString());
        Assert.Equal("tool", projected[3].GetProperty("role").GetString());
        Assert.Equal("user", projected[4].GetProperty("role").GetString());
        Assert.Equal(messages[2].Image!.DataUrl,
            projected[4].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public void PixelsSurvivePromptRefreshAndCheckpointUntilConsumedThenLeaveReceipts()
    {
        var source = Messages();
        var input = Guid.NewGuid();
        source[0] = source[0].WithSource(input);
        Assert.True(RuntimeStatusFrames.TryProject(source, "status", false, input, out var projected));
        Assert.Same(source[2].Image, projected[2].Image);
        var restored = source.Select(message => message.Image is null ? message : HarnessMessage.ToolResult(message.ToolCallId!, message.Content!)).ToList();
        MediaViewTool.PreservePendingMedia(source, restored);
        Assert.Same(source[2].Image, restored[2].Image);
        MediaViewTool.ReleaseMedia(restored);
        Assert.All(restored, message => Assert.Null(message.Image));
        Assert.Equal("visual receipt", restored[2].Content);
        Assert.Equal(4, OpenAiChatMessageTranslator.Translate(restored).Length);
        Assert.Throws<ProviderProtocolException>(() => MediaViewTool.PreservePendingMedia(source, []));
    }

    [Fact]
    public void GroupAndWireBudgetsBoundImagesWithoutEscapingBase64Expansion()
    {
        const string prefix = "data:image/png;base64,";
        // A file ceiling is not wire admission. Select the largest canonical
        // Base64 body fitting half the independent encoded group allowance.
        var encodedPerImage = HarnessProviderLimits.MaxMediaInputBytes / 2;
        var rawBytes = (encodedPerImage - prefix.Length) / 4 * 3;
        Assert.InRange(rawBytes, 1, MediaViewTool.MaxBytes);
        var image = new HarnessImageInput(prefix + Convert.ToBase64String(
            Enumerable.Repeat((byte)251, rawBytes).ToArray()));
        var budget = new MediaViewBudget();
        budget.Reserve(new HarnessToolResult("receipt", true, Image: image));
        budget.Reserve(new HarnessToolResult("receipt", true, Image: image));
        Assert.Throws<MediaViewBudgetExceededException>(() => budget.Reserve(new HarnessToolResult("receipt", true, Image: image)));
        Assert.True(OpenAiCompatibleRequestBuilder.SerializeChatRequest("qwen", Messages(image), true, 64).Length
            < HarnessProviderLimits.MaxMediaRequestBytes);
        var small = new HarnessImageInput("data:image/png;base64,AAAA");
        budget = new MediaViewBudget();
        for (var count = 0; count < 100; count++) budget.Reserve(new HarnessToolResult("receipt", true, Image: small));
        // Image count belongs to the selected provider, not Harness's transport budget.
    }

    [Fact]
    public void FileSnapshotCeilingDoesNotBypassEncodedGroupOrSerializedWireLimits()
    {
        Assert.Equal(25 * 1024 * 1024, MediaViewTool.MaxBytes);
        var image = new HarnessImageInput("data:image/png;base64," + Convert.ToBase64String(
            Enumerable.Repeat((byte)251, MediaViewTool.MaxBytes).ToArray()));
        Assert.True(image.DataUrl.Length > HarnessProviderLimits.MaxMediaInputBytes);
        Assert.Throws<MediaViewBudgetExceededException>(() => new MediaViewBudget().Reserve(new HarnessToolResult("receipt", true, Image: image)));
        // The visual wire limit is the conversation request bound plus the
        // unchanged encoded allowance, so one ceiling-sized file fits the wire
        // and is rejected by the group budget above; two cannot bypass the wire.
        List<HarnessMessage> twoImages =
        [
            HarnessMessage.User("Inspect both images."),
            HarnessMessage.Assistant(null, [new("first", "media_view", "{\"path\":\"a.png\"}"), new("second", "media_view", "{\"path\":\"b.png\"}")]),
            HarnessMessage.ToolResult("first", "visual receipt", image),
            HarnessMessage.ToolResult("second", "visual receipt", image)
        ];
        Assert.True(2L * image.DataUrl.Length > HarnessProviderLimits.MaxMediaRequestBytes);
        Assert.Throws<InvalidOperationException>(() =>
            OpenAiCompatibleRequestBuilder.SerializeChatRequest("qwen", twoImages, true, 64));
        Assert.Throws<InvalidOperationException>(() =>
            OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("qwen", twoImages, "auto"));
    }

    [Theory]
    [InlineData("0.27.1", true)]
    [InlineData("0.27.1+aeon.sm121a.dspark", true)]
    [InlineData("0.28.0", true)]
    [InlineData("0.10.0", false)]
    [InlineData("unknown", false)]
    [InlineData(null, false)]
    public void OldOrUnknownTokenizersAreNotAssumedMultimodal(string? version, bool expected) =>
        Assert.Equal(expected, OpenAiCompatibleContextService.SupportsVllmMultimodalCounting(version));
}
