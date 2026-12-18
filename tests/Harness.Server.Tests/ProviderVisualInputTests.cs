using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderVisualInputTests
{
    [Fact]
    public async Task ChildPromptMetricsRetainsTheSelectedModelReplayContract()
    {
        var inner = new ModelSupportMetrics();
        IProviderPromptMetricsCapability child = new ConversationPromptMetrics(inner, () => HarnessToolCatalog.ChildTools);
        var provider = TensorFoldContextServiceTests.Provider();
        Assert.Same(inner.Support, await child.GetModelSupportAsync(provider, TestContext.Current.CancellationToken));
        Assert.Same(provider, inner.Provider);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(null, null)]
    public async Task TensorFoldUsesValidatedModelRestrictionsWithinItsTransportSupport(bool? images, bool? videos)
    {
        var factory = new TensorFoldTestHttpClientFactory((request, _) =>
        {
            Assert.Equal("/prefix/v1/tokenize", request.RequestUri!.AbsolutePath);
            return Task.FromResult(TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
            {
                harness_tokenizer_version = 1,
                model = "selected-model",
                context_length = 8192,
                count = 1,
                capabilities = new { vision = images, video = videos }
            })));
        });
        var executor = TensorFoldProviderAdapterTests.CreateAdapter(factory).TurnExecutor;
        Assert.True(executor.SupportsImageToolResults);
        Assert.True(executor.SupportsVideoToolResults);
        var support = await executor.GetModelSupportAsync(TensorFoldContextServiceTests.Provider(),
            TestContext.Current.CancellationToken);

        Assert.Equal(images != false, support.Images);
        Assert.Equal(videos != false, support.Videos);
    }

    private sealed class ModelSupportMetrics : IProviderPromptMetricsCapability
    {
        internal HarnessProviderModelSupport Support { get; } = new(true, false, ProviderReasoningReplayPolicy.CurrentUserTurn);
        internal ProviderConfig? Provider { get; private set; }
        public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Provider = provider;
            return Task.FromResult(Support);
        }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token) => throw new NotSupportedException();
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) => throw new NotSupportedException();
    }
}

public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed class RestrictedVisualExecutor(IProviderTurnExecutor inner) : IProviderTurnExecutor
    {
        public string ProviderType => inner.ProviderType;
        public bool SupportsImageToolResults => inner.SupportsImageToolResults;
        public bool SupportsVideoToolResults => inner.SupportsVideoToolResults;
        internal int SupportCalls { get; private set; }
        internal string? SelectedModel { get; private set; }
        public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SupportCalls++;
            SelectedModel = provider.Model;
            return Task.FromResult(new HarnessProviderModelSupport(false, false));
        }
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => inner.ExecuteTurnAsync(provider, request, cancellationToken);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ProviderVisualInputCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ModelVisualRestrictionFailsBeforeFileReadInBothExecutionModes(bool inline)
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var turns = 0;
                var inner = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    turns++;
                    var call = new HarnessToolCall("model-view", MediaViewTool.Name, "{\"path\":\"does-not-exist.png\"}");
                    if (inline)
                    {
                        var result = await request.OrderedToolCallback!(new(call, []), token);
                        Assert.False(result.Success);
                        Assert.Null(result.Image);
                        Assert.Contains("No media was read or sent", result.Content);
                        return new("restricted-thread", "restricted-turn", "Image viewing unavailable.", null, [],
                            new(null, null, null), HarnessFinishReason.Completed);
                    }
                    if (turns == 1)
                        return new(null, null, null, null, [call], new(null, null, null), HarnessFinishReason.ToolCalls);
                    var receipt = Assert.Single(request.Messages, message => message.ToolCallId == call.CallId);
                    Assert.Contains("No media was read or sent", receipt.Content);
                    Assert.All(request.Messages, message => Assert.False(message.HasMediaInput));
                    return new(null, null, "Image viewing unavailable.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                }, supportsImageToolResults: true, supportsVideoToolResults: true);
                var executor = new RestrictedVisualExecutor(inner);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: inline ? null : new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100),
                    providerCapabilities: inline
                        ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                        : ProviderCapabilities.DeferredToolExecution);
                Assert.Equal(1, executor.SupportCalls);
                Assert.Equal(inline ? 1 : 2, turns);
                Assert.Equal(claim.ProviderModel, executor.SelectedModel);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
