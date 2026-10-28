using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VllmVideoViewTests
{
    internal static List<HarnessMessage> Messages(HarnessVideoInput? video = null, bool includeImage = true) =>
    [
        HarnessMessage.User("Inspect this clip and image."),
        HarnessMessage.Assistant(null, [new("clip", "media_view", "{\"path\":\"clip.mp4\"}"), new("image", "media_view", "{\"path\":\"image.png\"}")]),
        HarnessMessage.ToolResult("clip", "video receipt", video: video ?? new("data:video/mp4;base64," + Convert.ToBase64String(MediaViewVideoTests.ClipBytes("mp4")))),
        HarnessMessage.ToolResult("image", "image receipt", includeImage ? new("data:image/png;base64,AAAA") : null)
    ];

    [Fact]
    public void NativeVideoAndImageFollowSiblingResultsAndTokenizeMatchesGeneration()
    {
        var messages = Messages();
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("video-model", messages, true, 64));
        using var count = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("video-model", messages, "auto"));
        var projected = chat.RootElement.GetProperty("messages");
        Assert.Equal(projected.GetRawText(), count.RootElement.GetProperty("messages").GetRawText());
        Assert.Equal(5, projected.GetArrayLength());
        Assert.Equal("tool", projected[2].GetProperty("role").GetString());
        Assert.Equal("tool", projected[3].GetProperty("role").GetString());
        Assert.Equal("user", projected[4].GetProperty("role").GetString());
        var content = projected[4].GetProperty("content");
        Assert.Equal("video_url", content[1].GetProperty("type").GetString());
        Assert.Equal(messages[2].Video!.DataUrl, content[1].GetProperty("video_url").GetProperty("url").GetString());
        Assert.Equal("image_url", content[3].GetProperty("type").GetString());
    }

    [Fact]
    public void PendingMixedMediaSurvivesMaintenanceThenReleasesWithoutSerializingBytes()
    {
        var messages = Messages();
        var input = Guid.NewGuid();
        messages[0] = messages[0].WithSource(input);
        Assert.True(RuntimeStatusFrames.TryProject(messages, "status", false, input, out var projected));
        Assert.Same(messages[2].Video, projected[2].Video);
        var restored = messages.Select(message => message.HasMediaInput
            ? HarnessMessage.ToolResult(message.ToolCallId!, message.Content!) : message).ToList();
        MediaViewTool.PreservePendingMedia(messages, restored);
        Assert.Same(messages[2].Video, restored[2].Video);
        Assert.Same(messages[3].Image, restored[3].Image);
        Assert.DoesNotContain("base64", JsonSerializer.Serialize(messages));
        Assert.Throws<ProviderProtocolException>(() => MediaViewTool.PreservePendingMedia(messages, []));
        MediaViewTool.ReleaseMedia(restored);
        Assert.All(restored, message => Assert.False(message.HasMediaInput));
        Assert.Equal("video receipt", restored[2].Content);
        Assert.Equal(4, OpenAiChatMessageTranslator.Translate(restored).Length);
    }

    [Fact]
    public void ImagesAndVideosShareTransportBudgetAndLargeVideoUsesVisualEnvelope()
    {
        var data = new string('A', 14 * 1024 * 1024);
        var budget = new MediaViewBudget();
        budget.Reserve(new HarnessToolResult("receipt", true, Image: new(data)));
        budget.Reserve(new HarnessToolResult("receipt", true, Video: new(data)));
        Assert.Throws<MediaViewBudgetExceededException>(() => budget.Reserve(new HarnessToolResult("receipt", true, Video: new("A"))));
        // Media within the encoded allowance plus multi-MiB transcript text exceeds
        // the text request bound; the request uses the visual envelope instead.
        var video = new string('A', HarnessProviderLimits.MaxMediaInputBytes - 1024);
        var messages = Messages(new("data:video/mp4;base64," + video), includeImage: false);
        messages[0] = HarnessMessage.User(new string('t', 5 * 1024 * 1024));
        var bytes = OpenAiCompatibleRequestBuilder.SerializeChatRequest("video-model", messages, true, 64);
        Assert.InRange(bytes.Length, HarnessProviderLimits.MaxConversationRequestBytes + 1, HarnessProviderLimits.MaxMediaRequestBytes);
    }
}
