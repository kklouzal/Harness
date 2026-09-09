using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CompactionLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConfiguredVllmSummarizesExplicitReplaySource()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_COMPACTION_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_COMPACTION_MODEL");
        var sourcePath = Environment.GetEnvironmentVariable("HARNESS_TEST_COMPACTION_SOURCE");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(sourcePath))
            Assert.Skip("Set HARNESS_TEST_COMPACTION_BASE_URL, MODEL and SOURCE for explicit read-only source replay against a real provider.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var bytes = await File.ReadAllBytesAsync(sourcePath!, timeout.Token);
        var source = JsonSerializer.Deserialize<ReplaySource>(bytes)!;
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Compaction replay",
            ProviderTypes.Vllm, new Uri(endpoint!), model!, TimeSpan.FromSeconds(600), true, 0);
        var factory = new Factory();
        var adapter = new VllmProviderAdapter(new(factory), new(factory), new(factory), new(factory));
        var service = new ProviderCompactionService(new(), new Registry(provider),
            new CurrentIdentity(new CurrentUser(provider.OwnerUserId, "Replay")), new([adapter]));
        var messages = HarnessTranscript.Create("", source.Messages, source.Tools.Select(tool => tool.IsSummary
            ? tool with { ArgumentsJson = HarnessTranscript.SummaryDerivedArguments() } : tool).ToArray());
        var admission = await service.GetConversationSummaryAdmissionAsync(provider, timeout.Token);
        var prepared = await service.TryPrepareRecentConversationAsync(provider,
            new(null, null, messages), admission, 8192, timeout.Token);
        Assert.NotNull(prepared);
        output.WriteLine("source_sha256={0}; context_maximum={1}; prompt_tokens={2}; requested_completion_tokens={3}; target_characters={4}",
            Convert.ToHexStringLower(SHA256.HashData(bytes)), admission.ContextMaximum,
            prepared.PromptTokens, prepared.RequestedCompletionTokens, prepared.TargetCharacters);

        if (Environment.GetEnvironmentVariable("HARNESS_TEST_COMPACTION_REPRODUCE_1024") == "1")
        {
            var failure = await Assert.ThrowsAsync<CompactionProviderUnavailableException>(() =>
                service.SummarizePreparedConversationAsync(provider, prepared with { RequestedCompletionTokens = 1024 }, timeout.Token));
            Assert.Contains("exhausted its output token limit", failure.Message);
            output.WriteLine("old_budget_failure={0}", failure.Message);
        }

        var result = await service.SummarizePreparedConversationAsync(provider, prepared, timeout.Token);
        Assert.False(string.IsNullOrWhiteSpace(result.Content));
        Assert.InRange(result.Content.Length, 1, ProviderCompactionService.SpillCeilingCharacters(8192));
        output.WriteLine("completed; completion_tokens={0}; summary_characters={1}", result.CompletionTokens, result.Content.Length);
        // Source and summary may be private. Only write the summary at an explicitly supplied path.
        if (Environment.GetEnvironmentVariable("HARNESS_TEST_COMPACTION_SUMMARY") is { Length: > 0 } artifact)
            await File.WriteAllTextAsync(artifact, result.Content, timeout.Token);
    }

    private sealed record ReplaySource(HarnessDurableMessage[] Messages, HarnessDurableToolExecution[] Tools);

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class Registry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(provider);
    }
}
