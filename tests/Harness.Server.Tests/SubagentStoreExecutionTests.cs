using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public Task DeferredChildReceivesSharedWorkspaceAndScopedToolsAndRejectsNestedDispatch() => VerifyChildExecution(false);

    [PostgreSqlFact]
    public Task InlineChildReceivesSharedWorkspaceAndScopedToolsAndRejectsNestedDispatch() => VerifyChildExecution(true);

    private static async Task VerifyChildExecution(bool inline)
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(f.ConnectionString));
            Assert.Equal(child.Id, claim.Id);
            Assert.True(claim.IsSubagent);
            if (inline) claim = claim with { ProviderType = ProviderTypes.Codex, ProviderBaseUrl = null };
            var root = Directory.CreateTempSubdirectory("harness-subagent-execution-").FullName;
            try
            {
                var workspace = TestWorkspaces.Create(root);
                var expectedDirectory = workspace.EnsureAgentWorkspace(f.Parent.OwnerUserId, f.Parent.AgentId);
                await File.WriteAllTextAsync(Path.Combine(expectedDirectory, "shared-evidence.txt"), "Parent evidence", f.Token);
                var metrics = new ChildMetrics();
                var turns = 0;
                var executor = new ChildExecutor(claim.ProviderType, async request =>
                {
                    turns++;
                    Assert.NotNull(request.Tools);
                    Assert.Equal(HarnessToolCatalog.ChildTools.Select(tool => tool.Name), request.Tools.Select(tool => tool.Name));
                    Assert.DoesNotContain(request.Tools, tool => tool.Name == SubagentTools.SubagentName);
                    Assert.Contains("Original instructions", request.Messages[0].Content);
                    Assert.Contains(SubagentTools.SystemPrompt, request.Messages[0].Content);
                    // No workspace path crosses to the native worker, which has none (spec 9.2.2): its managed directory stands in.
                    if (inline) Assert.Null(request.WorkingDirectory);
                    var read = new HarnessToolCall("shared-read", FileTools.ReadName, "{\"path\":\"shared-evidence.txt\"}");
                    var forbidden = new HarnessToolCall("nested-attempt", SubagentTools.SubagentName,
                        "{\"action\":\"create\",\"title\":\"Nested\",\"prompt\":\"Must never be created\"}");
                    if (inline)
                    {
                        var readResult = await request.OrderedToolCallback!(new(read, []), f.Token);
                        Assert.True(readResult.Success);
                        Assert.Contains("Parent evidence", readResult.Content);
                        var result = await request.OrderedToolCallback!(new(forbidden, []), f.Token);
                        Assert.False(result.Success);
                        Assert.Contains("cannot create or manage subagents", result.Content);
                    }
                    else if (turns == 1)
                        return new(null, null, null, null, [read, forbidden], new(null, null, null), HarnessFinishReason.ToolCalls);
                    else
                    {
                        var results = request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).ToArray();
                        Assert.Equal(2, results.Length);
                        Assert.Contains(results, result => result.Content!.Contains("Parent evidence", StringComparison.Ordinal));
                        Assert.Contains(results, result => result.Content!.Contains("cannot create or manage subagents", StringComparison.Ordinal));
                    }
                    return new(inline ? "child-thread" : null, inline ? "child-turn" : null,
                        "Inspected shared evidence. Nested delegation was rejected. No files changed.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                });
                await RunWorker.ExecuteClaimedRunAsync(f.ConnectionString, workspace, claim, executor,
                    inline ? null : metrics,
                    inline ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                        : ProviderCapabilities.DeferredToolExecution,
                    cancellationToken: f.Token,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
                    providerNativeContinuation: inline ? new ChildNativeScope() : null,
                    contextStatusService: new(new()), subagents: f.Store);
                Assert.Equal(inline ? 1 : 2, turns);
                if (!inline) Assert.True(metrics.ScopedCounts > 0);
                Assert.Equal("succeeded", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", child.Id)));
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM tool_executions WHERE run_id=@child AND status='execution_failed'", ("child", child.Id)));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    private sealed class ChildExecutor(string providerType, Func<HarnessTurnRequest, Task<HarnessTurnResult>> execute) : IProviderTurnExecutor
    {
        public string ProviderType => providerType;
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken token) => execute(request);
    }

    private sealed class ChildNativeScope : IProviderNativeContinuationCapability
    {
        public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken token) => Task.FromResult("subagent-test");
    }

    private sealed class ChildMetrics(bool requireScoped = true) : IProviderPromptMetricsCapability
    {
        internal int ScopedCounts { get; private set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 100_000), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => GetMetadataAsync(provider, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice,
            CancellationToken token) => requireScoped
                ? throw new InvalidOperationException("A child must count its effective tools explicitly.")
                : Task.FromResult(100);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice,
            IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            if (requireScoped) Assert.Same(HarnessToolCatalog.ChildTools, tools);
            ScopedCounts++;
            return Task.FromResult(100);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) => throw new InvalidOperationException("No summarization inference is expected.");
    }
}
