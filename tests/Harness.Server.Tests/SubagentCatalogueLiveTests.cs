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
    // gemma4-26b-a4b on TensorFold (review/subagents/plan-audit-fixes.md).
    private const int CodingRootRecordedDelta = 16;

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
        var (before, childBefore, _, _) = SubagentToolsTests.ScheduleTenCatalogues();
        var after = HarnessToolCatalog.All;
        var none = await Count([]);
        var (rootBefore, rootAfter) = (await Count(before), await Count(after));
        var (childOld, childNew) = (await Count(childBefore), await Count(HarnessToolCatalog.ChildTools));
        var (fourTools, twoTools) = (await Count(SubagentToolsTests.ScheduleTenDelegationTools), await Count(SubagentTools.ToolDefinitions));
        // Releases 2 and 3 against release 1 (the board, siblings and nesting must not cost a non-delegating agent more).
        var rootReleaseOne = await Count(withoutDelegation.Concat(SubagentToolsTests.ReleaseOneDelegationTools).ToArray());
        var childReleaseOne = await Count(HarnessToolCatalog.ChildTools.Where(tool => tool.Name != SubagentTools.TeamName)
            .Append(SubagentToolsTests.ReleaseOneDelegationTools[1]).ToArray());
        var delegatingChild = await Count(HarnessToolCatalog.DelegatingChildTools);
        SubagentLiveScenarioTests.Record(output, $"model {model}: no tools {none}; root catalogue {rootBefore} -> {rootAfter} ({rootAfter - rootBefore:+#;-#;0}); " +
            $"child catalogue {childOld} -> {childNew} ({childNew - childOld:+#;-#;0}); delegation tools alone {fourTools - none} -> {twoTools - none}; " +
            $"release 1 -> now: root {rootReleaseOne} -> {rootAfter} ({rootAfter - rootReleaseOne:+#;-#;0}), " +
            $"leaf member {childReleaseOne} -> {childNew} ({childNew - childReleaseOne:+#;-#;0}), delegating member {delegatingChild}");
        Assert.True(rootAfter <= rootBefore, $"The root catalogue grew from {rootBefore} to {rootAfter} tokens.");
        Assert.True(rootAfter <= rootReleaseOne, $"The root catalogue grew from {rootReleaseOne} (release 1) to {rootAfter} tokens.");
    }

    // Release 4 (implementation-r4.md): isolated worktrees change only coding catalogues. Agents without a coding worktree keep
    // their lists (SubagentWorktreeToolTests asserts identity); this counts what the coding variants cost per call.
    [Fact]
    public async Task IsolatedWorktreesChangeOnlyCodingCatalogues()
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
        var chat = await Count(HarnessToolCatalog.ForConversation(false, false));
        var chatChild = await Count(HarnessToolCatalog.ForConversation(true, false));
        var codingBefore = await Count([.. HarnessToolCatalog.All, .. GitTools.Definitions]);
        var codingAfter = await Count(HarnessToolCatalog.ForConversation(false, false, coding: true));
        var sharedChild = await Count(HarnessToolCatalog.ForConversation(true, false, coding: true));
        var isolatedChild = await Count(HarnessToolCatalog.ForConversation(true, false, coding: true, ownWorktree: true));
        SubagentLiveScenarioTests.Record(output, $"model {model}: chat root {chat}, chat member {chatChild} (unchanged lists); coding root " +
            $"{codingBefore} -> {codingAfter} ({codingAfter - codingBefore:+#;-#;0}); coding shared member {sharedChild}; isolated member " +
            $"{isolatedChild} ({isolatedChild - sharedChild:+#;-#;0} for git_checkpoint and git_sync)");
        Assert.Equal(await Count(HarnessToolCatalog.All), chat);
    }

    // The plan-conformance audit (review/subagents/plan-audit-fixes.md): every catalogue variant against its schema-10
    // counterpart (the four subagent_* tools, the schema-10 child ask_user text, the plain git tools). Plan section 4: an
    // agent that never delegates pays no more per call than at schema 10, coding roots included.
    [Fact]
    public async Task EveryCatalogueAgainstSchemaTen()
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
        var (chatTen, chatLeafTen, codingTen, codingLeafTen) = SubagentToolsTests.ScheduleTenCatalogues();
        var counts = new (string Name, int Count, int? Ten)[]
        {
            ("chat root", await Count(HarnessToolCatalog.ForConversation(false, false)), await Count(chatTen)),
            ("chat leaf member", await Count(HarnessToolCatalog.ForConversation(true, false)), await Count(chatLeafTen)),
            ("chat delegating member", await Count(HarnessToolCatalog.ForConversation(true, false, delegates: true)), null),
            ("coding root", await Count(HarnessToolCatalog.ForConversation(false, false, coding: true)), await Count(codingTen)),
            ("coding shared member", await Count(HarnessToolCatalog.ForConversation(true, false, coding: true)), await Count(codingLeafTen)),
            ("coding shared delegating member", await Count(HarnessToolCatalog.ForConversation(true, false, coding: true, delegates: true)), null),
            ("coding isolated member", await Count(HarnessToolCatalog.ForConversation(true, false, coding: true, ownWorktree: true)), null),
            ("coding delegating isolated member",
                await Count(HarnessToolCatalog.ForConversation(true, false, coding: true, delegates: true, ownWorktree: true)), null),
        };
        SubagentLiveScenarioTests.Record(output, $"model {model}: " + string.Join("; ", counts.Select(item => item.Ten is { } ten
            ? $"{item.Name} {ten} -> {item.Count} ({item.Count - ten:+#;-#;0})" : $"{item.Name} {item.Count}")));
        var chat = counts.Single(item => item.Name == "chat root");
        Assert.True(chat.Count <= chat.Ten, $"The chat root catalogue costs {chat.Count} tokens per call; schema 10's cost {chat.Ten}.");
        // A coding root pays for the four isolated-worktree properties (subagent isolation and discard_unmerged, git_inspect
        // ref, git_sync source) and one sentence: the recorded remaining delta (plan-audit-fixes.md), which must not grow.
        var coding = counts.Single(item => item.Name == "coding root");
        Assert.True(coding.Count - coding.Ten <= CodingRootRecordedDelta,
            $"The coding root catalogue costs {coding.Count} tokens per call, {coding.Count - coding.Ten} more than schema 10's {coding.Ten}.");
    }
}
