using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillBoundaryLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConfiguredVllmCapturesSkillLiteralBoundaries()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_FUNCTION_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_FUNCTION_MODEL");
        var artifact = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_BOUNDARY_ARTIFACT");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(artifact))
            Assert.Skip("Set provider endpoint, model and HARNESS_TEST_SKILL_BOUNDARY_ARTIFACT for one bounded attribution request.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var evidenceId = "cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90";
        SkillLearningEvidence[] evidence = [new(evidenceId, "tool",
            "Controlled CSV repair fixture: Python naive text.split(',') failed an exact row assertion because a quoted field contained a comma. Using csv.DictReader(io.StringIO(text.removeprefix('\\ufeff'))) preserved headers and fields. Checks passed for a BOM-prefixed header, two rows, a quoted comma, and an embedded newline. This establishes string parsing for this fixture, not byte identity or all CSV dialects.", false)];
        var routine = new SkillRoutine("Parse BOM-prefixed CSV with embedded commas and newlines using csv.DictReader",
            "Avoid naive splitting and BOM-corrupted headers.", [evidenceId], "Other dialects are not established.");
        var references = new SkillLearningReferences(evidence);
        HarnessMessage[] messages = [HarnessMessage.Instruction(SkillLearningContract.SystemPrompt), HarnessMessage.User(ModelInputJson.Serialize(new
        {
            instruction = "Distill this routine into a complete reusable procedure. No existing skill covers it. For this controlled fixture include the concrete text.removeprefix(...) expression with a Python string literal so its BOM handling can be checked independently.",
            routine = references.Project(routine),
            evidence = references.Evidence,
            related = Array.Empty<object>()
        }))];
        var temperature = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_TEMPERATURE") is string configuredTemperature
            ? double.Parse(configuredTemperature, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var thinking = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_THINKING") is string configuredThinking && bool.Parse(configuredThinking);
        Assert.InRange(temperature, 0, 2);
        var payload = JsonNode.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(model!, messages,
            SkillLearningContract.CompletionTokens, temperature, enableThinking: thinking, function: SkillLearningWorker.DistillationFunction))!.AsObject();
        payload["return_token_ids"] = true;
        payload["return_prompt_text"] = true;
        await File.WriteAllTextAsync(artifact + ".request.json", payload.ToJsonString(), timeout.Token);
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        using var response = await client.PostAsJsonAsync(new Uri(new Uri(endpoint!), "v1/chat/completions"), payload, timeout.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        await File.WriteAllBytesAsync(artifact + ".response.json", bytes, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(bytes);
        output.WriteLine("usage={0}; finish={1}; raw evidence saved to explicit artifact path", document.RootElement.GetProperty("usage"),
            document.RootElement.GetProperty("choices")[0].GetProperty("finish_reason"));
        Assert.True(document.RootElement.GetProperty("choices")[0].TryGetProperty("token_ids", out var ids) && ids.GetArrayLength() > 0);
    }
}
