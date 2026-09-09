using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task ChildContextEstimateAndCompactionMeasureEffectiveInstructionsAndTools()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Execute("""
                UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child;
                INSERT INTO tool_executions (
                    id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                    provider_result_content,command,status,stdout,stderr,exit_code,
                    requested_at,started_at,completed_at)
                SELECT gen_random_uuid(),@owner,@agent,@child_conversation,@child,n,n,
                       'bounded-iteration-' || n,gen_random_uuid(),'exec','{}','Verified test output',
                       'inspect','succeeded','','',0,clock_timestamp(),clock_timestamp(),clock_timestamp()
                FROM generate_series(1,2) n;
                """, ("child", child.Id), ("child_conversation", child.Conversation));
            var configuration = PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused");
            var plugin = new ChildContextMetricsPlugin(f.Parent.ProviderType);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var context = new ConversationContextService(configuration, adapters, new ProviderPluginDescriptorCatalog(adapters));
            var estimate = await context.EstimateAsync(child.Conversation, f.Parent.OwnerUserId,
                "Candidate follow-up", f.Token, child.Id);
            Assert.NotNull(estimate);
            Assert.Equal(2, plugin.ScopedCounts);

            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(await registry.GetDefaultChatAsync(f.Parent.OwnerUserId, f.Token));
            var policy = new CompactionPolicySettings(70, 1000, 16);
            var summary = new ProviderCompactionService(policy, registry,
                new CurrentIdentity(new(f.Parent.OwnerUserId, "Context owner")), adapters);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var maintenance = new ConversationCompactionMaintenance(configuration, policy,
                new StaticRuntimeSettingsAccessor(16), adapters, summary, broadcaster,
                NullLogger<ConversationCompactionMaintenance>.Instance);
            await maintenance.TryMaintainConversationAsync(f.Parent.OwnerUserId, child.Conversation, child.Id, provider, f.Token);
            Assert.Equal(3, plugin.ScopedCounts);
        });
    }

    private sealed class ChildContextMetricsPlugin(string type) : IProviderPlugin, IProviderPromptMetricsCapability
    {
        internal int ScopedCounts { get; private set; }
        public ProviderPluginDescriptor Descriptor { get; } = new(type, "Child context test", ProviderCapabilities.PromptMetrics, []);
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 100_000), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => GetMetadataAsync(provider, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token) => throw new InvalidOperationException("Child counting must bind its advertised tools.");
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            Assert.Same(HarnessToolCatalog.ChildTools, tools);
            Assert.Contains("Original instructions", messages[0].Content);
            Assert.Contains(SubagentTools.SystemPrompt, messages[0].Content);
            ScopedCounts++;
            return Task.FromResult(100);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) => throw new InvalidOperationException("No summary inference is required below the context pressure threshold.");
    }
}
