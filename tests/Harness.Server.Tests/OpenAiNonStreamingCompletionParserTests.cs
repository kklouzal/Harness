using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OpenAiNonStreamingCompletionParserTests
{
    [Fact]
    public void ParsesOneBoundedAssistantChoiceIntoTheNeutralCompletionContract()
    {
        using var document = JsonDocument.Parse("""
            {
              "choices":[{
                "index":0,
                "finish_reason":"stop",
                "message":{"role":"assistant","content":"answer","tool_calls":[]}
              }],
              "usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}
            }
            """);

        var completion = OpenAiNonStreamingCompletionParser.Parse(
            document.RootElement, "test provider");

        Assert.Equal("answer", completion.Content);
        Assert.Equal(HarnessFinishReason.Completed, completion.FinishReason);
        Assert.Equal(new HarnessTextUsage(3, 2, 5), completion.Usage);
    }

    [Theory]
    [InlineData("null", "null_content", "length")]
    [InlineData("false", "invalid_content_type", "stop")]
    public void InvalidTextShapeRetainsOnlySafeDiagnostics(string content, string category, string finish)
    {
        using var document = JsonDocument.Parse("{\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish
            + "\",\"message\":{\"role\":\"assistant\",\"content\":" + content
            + ",\"reasoning_content\":\"PRIVATE_REASONING\"}}],\"usage\":{\"prompt_tokens\":3,\"completion_tokens\":2,\"total_tokens\":5}}");
        var error = Assert.Throws<ProviderTextCompletionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test"));
        Assert.Contains(category, error.Message);
        Assert.Contains("completion_tokens=2", error.Message);
        Assert.Contains(finish == "length" ? "OutputLimit" : "Completed", error.Message);
        Assert.DoesNotContain("PRIVATE_REASONING", error.Message);
    }

    public static TheoryData<string> InvalidEnvelopes => new()
    {
        "{}",
        "{\"choices\":[]}",
        "{\"choices\":[{\"index\":1,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\"}}]}",
        "{\"choices\":[{\"index\":0,\"finish_reason\":\"unknown\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\"}}]}",
        "{\"choices\":[{\"index\":0,\"finish_reason\":\"tool_calls\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\",\"tool_calls\":[]}}]}",
        "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"user\",\"content\":\"answer\"}}]}",
        "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\",\"tool_calls\":[{}]}}]}",
        "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\"}}],\"usage\":{\"prompt_tokens\":-1,\"completion_tokens\":2,\"total_tokens\":1}}",
        "{\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\"}}],\"usage\":{},\"usage\":{}}"
    };

    [Theory]
    [InlineData("null")]
    [InlineData("\"0\"")]
    [InlineData("false")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void RejectsNonNumericChoiceIndexAsProtocolFailure(string index)
    {
        using var document = JsonDocument.Parse(
            "{\"choices\":[{\"index\":" + index
            + ",\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"answer\"}}]}");

        Assert.ThrowsAny<ProviderProtocolException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test provider"));
    }

    [Theory]
    [MemberData(nameof(InvalidEnvelopes))]
    public void RejectsMalformedOrSemanticallyInvalidProviderEnvelopes(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.ThrowsAny<ProviderProtocolException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test provider"));
    }
}
