using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ToolPairMaintenanceMeasuresEffectiveToolsAndInstructions(
        bool childConversation, bool pinnedRun)
    {
        await WithStore(async f =>
        {
            var child = childConversation ? await f.Create() : null;
            var conversationId = child?.Conversation ?? f.Parent.ConversationId;
            var runId = child?.Id ?? f.Parent.Id;
            if (child is null)
                await f.Execute("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Inspect the assigned boundary.');
                    """);
            await f.Execute("""
                UPDATE conversations SET reasoning_effort='none'
                WHERE id=@target_conversation AND owner_user_id=@owner;
                UPDATE runs SET status='running',started_at=clock_timestamp(),provider_reasoning_effort='high',
                    multi_user_channel=FALSE,disabled_tools=CASE WHEN @pinned THEN '{}'::text[] END
                WHERE id=@target_run AND owner_user_id=@owner;
                INSERT INTO tool_executions (
                    id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                    provider_result_content,command,status,stdout,stderr,exit_code,
                    requested_at,started_at,completed_at)
                VALUES (gen_random_uuid(),@owner,@agent,@target_conversation,@target_run,2,2,
                    'completed-pair',gen_random_uuid(),'exec','{}','Verified output','inspect',
                    'succeeded','','',0,clock_timestamp(),clock_timestamp(),clock_timestamp());
                """, ("target_conversation", conversationId), ("target_run", runId), ("pinned", pinnedRun));
            // The parent conversation is a multi-user channel now, while the target run was claimed
            // without the block (its stored set is empty): a pinned run measures its snapshot, an unpinned
            // pass the binding, whose memory lookups are blocked (MultiUserMemoryLookups). A subagent child is
            // never bound itself, but an unpinned pass judges it by its team's root conversation (schema 34), so
            // it loses the retrieval tools too (docs/channels.md#multi-user-channels).
            await f.Execute("""
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Multi-user account','test-managed-channel','{}','authenticated',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                    conversation_kind,native_scope_id,native_conversation_id,multi_user)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@conversation,'Multi-user room','group','server','room',TRUE);
                """, ("account", Guid.NewGuid()));

            var configuration = PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused");
            var registry = new ProviderRegistryStore(configuration);
            var provider = Assert.IsType<ProviderConfig>(
                await registry.GetDefaultChatAsync(f.Parent.OwnerUserId, f.Token));
            var expectedEffort = pinnedRun ? "high" : "none";
            // A status frame retained in the current window cannot be removed by
            // tool-pair summaries, so its text is charged in the fixed base.
            const string status = "[Harness context status]\nRuntime: retained tool-pair base.\n[/Harness context status]";
            await f.Execute("""
                INSERT INTO runtime_status_frames(scope_id,window_key,anchor_message_id,run_id,system_role,content)
                SELECT m.execution_scope_id,@window,m.id,m.run_id,true,@status
                FROM messages m WHERE m.run_id=@target_run AND m.run_sequence=0 AND m.role='user';
                """, ("window", SkillContextSession.WindowKey(null, provider, expectedEffort)),
                ("status", status), ("target_run", runId));
            var catalog = childConversation ? HarnessToolCatalog.ChildTools : HarnessToolCatalog.All;
            var expectedTools = pinnedRun ? catalog : catalog.Where(tool => !MultiUserMemoryLookups.IsRetrieval(tool.Name) && tool.Name != TaskLedgerTool.Name).ToArray();
            var plugin = new ToolPairScopedMetricsPlugin(provider.Type, expectedTools, expectedEffort);
            var adapters = new ProviderAdapterCatalog([plugin]);
            var policy = new CompactionPolicySettings(70, 1000, 16);
            var summary = new ProviderCompactionService(policy, registry,
                adapters);
            var maintenance = new ToolPairCompactionMaintenance(configuration, policy, adapters, summary,
                NullLogger<ToolPairCompactionMaintenance>.Instance);

            await maintenance.MaintainConversationAsync(f.Parent.OwnerUserId, conversationId, provider,
                DateTime.UtcNow, f.Token, pinnedRun ? runId : null);

            Assert.NotEmpty(plugin.CountedInstructions);
            var effective = Assert.Single(plugin.CountedInstructions,
                instruction => instruction.Contains("Original instructions", StringComparison.Ordinal));
            if (childConversation) Assert.Contains(SubagentTools.SystemPrompt, effective, StringComparison.Ordinal);
            else Assert.DoesNotContain(SubagentTools.SystemPrompt, effective, StringComparison.Ordinal);
            Assert.Equal(!childConversation && !pinnedRun,
                effective.Contains(MultiUserChannel.PromptBlock, StringComparison.Ordinal));
            Assert.Contains(plugin.CountedContents, content => content == status);
        });
    }

    private sealed class ToolPairScopedMetricsPlugin(string type, IReadOnlyList<HarnessToolDefinition> expectedTools, string effort)
        : IProviderPlugin, IProviderPromptMetricsCapability
    {
        internal List<string> CountedInstructions { get; } = [];
        internal List<string> CountedContents { get; } = [];
        public ProviderPluginDescriptor Descriptor { get; } =
            new(type, "Tool-pair scope test", ProviderCapabilities.PromptMetrics, []);

        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 100_000),
                new(ProviderCompatibilityState.Compatible, null)));

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
            GetMetadataAsync(provider, token);

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token) =>
            throw new InvalidOperationException("Maintenance must pass its selected tools and reasoning mode.");

        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools,
            HarnessPromptMeasurementOptions options, CancellationToken token)
        {
            // An unchanged catalogue is passed as is; a filtered one must hold exactly the expected tools, in order.
            if (expectedTools is HarnessToolDefinition[]) Assert.Equal(expectedTools.Select(tool => tool.Name), tools.Select(tool => tool.Name));
            else Assert.Same(expectedTools, tools);
            Assert.Equal(effort, options.ReasoningEffort);
            HarnessTranscript.Validate(messages);
            CountedInstructions.Add(messages[0].Content!);
            CountedContents.AddRange(messages.Select(message => message.Content).OfType<string>());
            return Task.FromResult(100);
        }

        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) =>
            throw new InvalidOperationException("No summary is needed below the pressure threshold.");
    }
}
