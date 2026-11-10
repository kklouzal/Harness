using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The per-call prompt tokens of the real foreground catalogue with the two team tools against the same catalogue with the
/// four schema-10 tools, counted by a live TensorFold tokenizer (its exact /v1/tokenize over the chat request Harness sends).
/// Opt-in: set HARNESS_TEST_TENSORFOLD_BASE_URL and HARNESS_TEST_TENSORFOLD_MODEL. Prints the counts (and appends them to
/// HARNESS_TEST_SUBAGENT_RECORD when set) for the record
/// (review/subagents/implementation-r1.md); the offline byte guard is SubagentToolsTests.DelegationToolsCostNoMoreThanTheFourTheyReplaced.
/// </summary>
public sealed class SubagentCatalogueLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task TeamToolsAddNoPromptTokensForAnAgentThatNeverDelegates()
    {
        var baseUrl = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model),
            "Set HARNESS_TEST_TENSORFOLD_BASE_URL and HARNESS_TEST_TENSORFOLD_MODEL to count against a live tokenizer.");
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl!.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
        var token = TestContext.Current.CancellationToken;
        async Task<int> Count(IReadOnlyList<HarnessToolDefinition> tools)
        {
            var payload = OpenAiCompatibleRequestBuilder.SerializeChatRequest(model!, [HarnessMessage.User("Hello.")], stream: false,
                maxCompletionTokens: 1, tools: tools, providerType: ProviderTypes.TensorFold);
            using var response = await client.PostAsync("v1/tokenize", new ByteArrayContent(payload)
            {
                Headers = { ContentType = new("application/json") }
            }, token);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return body.RootElement.GetProperty("count").GetInt32();
        }
        var withoutDelegation = HarnessToolCatalog.All.Where(tool => !SubagentTools.IsKnown(tool.Name)).ToArray();
        var before = withoutDelegation.Concat(SubagentToolsTests.ScheduleTenDelegationTools).ToArray();
        var after = HarnessToolCatalog.All;
        var childBefore = HarnessToolCatalog.ChildTools.Where(tool => tool.Name != SubagentTools.TeamName)
            .Append(AskUserTool.ToolDefinition with { Description = SubagentToolsTests.ScheduleTenChildAskUserDescription }).ToArray();
        var none = await Count([]);
        var (rootBefore, rootAfter) = (await Count(before), await Count(after));
        var (childOld, childNew) = (await Count(childBefore), await Count(HarnessToolCatalog.ChildTools));
        var (fourTools, twoTools) = (await Count(SubagentToolsTests.ScheduleTenDelegationTools), await Count(SubagentTools.ToolDefinitions));
        SubagentLiveScenarioTests.Record(output, $"model {model}: no tools {none}; root catalogue {rootBefore} -> {rootAfter} ({rootAfter - rootBefore:+#;-#;0}); " +
            $"child catalogue {childOld} -> {childNew} ({childNew - childOld:+#;-#;0}); delegation tools alone {fourTools - none} -> {twoTools - none}");
        Assert.True(rootAfter <= rootBefore, $"The root catalogue grew from {rootBefore} to {rootAfter} tokens.");
    }
}
