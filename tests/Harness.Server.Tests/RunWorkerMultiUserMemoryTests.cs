using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Memory lookups in multi-user channels (MultiUserMemoryLookups, owner decision 2026-11-10): a multi-user conversation's runs,
// its sub-conversations' runs and their subagent children take the memory retrieval tools as switched off, so the catalog
// leaves them out and dispatch refuses them; memory_edit stays; a binding that allows lookups, or a single-user one, keeps them.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static readonly string[] Retrieval = [MemoryTools.SearchName, MemoryTools.GetName, MemoryTools.ListName];

    private static async Task<string[]> ToolExclusionsAsync(Fixture fixture, Guid conversation)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT harness_run_tool_exclusions(@owner,@conversation)", connection);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("conversation", conversation);
        return (string[])(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerMultiUserMemoryCases
    {
        [PostgreSqlFact]
        public async Task AMultiUserConversationsRunsAndChildrenCannotLookUpMemoryUnlessTheBindingAllowsIt()
        {
            var fixture = await CreateFixture();
            await ConfigureCodexProvider(fixture);
            var token = TestContext.Current.CancellationToken;
            try
            {
                var bindingId = Guid.NewGuid();
                // The binding's own switch (memory_get) comes first and is not repeated.
                await ExecuteMultiUserSqlAsync(fixture, """
                    INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Multi-user account',@type,'{}','authenticated',TRUE);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                        conversation_kind,native_scope_id,native_conversation_id,multi_user,disabled_tools)
                    VALUES(@binding,@owner,@account,@agent,@conversation,'Multi-user room','group','server','room',TRUE,
                        ARRAY['exec','memory_get']);
                    """, ("account", Guid.NewGuid()), ("binding", bindingId));
                Assert.Equal(["exec", MemoryTools.GetName, MemoryTools.SearchName, MemoryTools.ListName, TaskLedgerTool.Name],
                    await ToolExclusionsAsync(fixture, fixture.ConversationId));

                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString, token))!;
                Assert.Equal(fixture.RunId, claim.Id);
                Assert.Superset(Retrieval.ToHashSet(), claim.DisabledTools.ToHashSet());
                IReadOnlyList<HarnessToolDefinition>? advertised = null;
                var results = await SshTurnAsync(fixture, claim, null!, new RecordingExecRuntime(Workspace(fixture)),
                    [(MemoryTools.SearchName, new { query = "what is the owner's address?" })],
                    new ToolCallPolicyChain([new ChannelToolsPolicy()]), request => advertised = request.Tools);
                Assert.DoesNotContain(advertised!, tool => Retrieval.Contains(tool.Name));
                // Creating memory stays.
                Assert.Contains(advertised!, tool => tool.Name == MemoryTools.EditName);
                var refusal = JsonNode.Parse(results[0].Content)!;
                Assert.Equal(ChannelToolsPolicy.PolicyName, (string)refusal["policy"]!);
                Assert.Contains("memory lookups are off in this channel", (string)refusal["error"]!, StringComparison.Ordinal);

                // Context counting without a run follows the latest claimed run's set.
                var resolved = await ConversationToolCatalog.ResolveAsync(false, fixture.ConnectionString, fixture.UserId, fixture.ConversationId, token);
                Assert.DoesNotContain(resolved, tool => Retrieval.Contains(tool.Name));

                // A subagent child of that run inherits the set, though it is not bound itself.
                var child = Guid.NewGuid();
                await ExecuteMultiUserSqlAsync(fixture, """
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Multi-user child');
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status)
                    VALUES(@tool,@owner,@agent,@conversation,@parent,90,90,'delegate',gen_random_uuid(),
                        'subagent_create','{}','subagent_create','pending');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at) VALUES(@task,@owner,@child,'cancelled',clock_timestamp());
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id)
                    VALUES(@task,@owner,@conversation,@conversation,@child,'task-1','Child task',@tool);
                    INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,
                        parent_execution_scope_id,child_conversation_id,member_id)
                    SELECT @task,@owner,@conversation,@parent,execution_scope_id,@child,@task FROM runs WHERE id=@parent;
                    """, ("child", child), ("tool", Guid.NewGuid()), ("task", Guid.NewGuid()), ("parent", claim.Id));
                Assert.Superset(Retrieval.ToHashSet(), (await ToolExclusionsAsync(fixture, child)).ToHashSet());

                // Allowed for the binding: only its own switches remain, for the next claim.
                await ExecuteMultiUserSqlAsync(fixture, "UPDATE channel_bindings SET allow_memory_lookups=TRUE WHERE id=@binding", ("binding", bindingId));
                Assert.Equal(["exec", MemoryTools.GetName, TaskLedgerTool.Name], await ToolExclusionsAsync(fixture, fixture.ConversationId));
                // A single-user binding never adds them, and only a multi-user binding can allow lookups.
                await ExecuteMultiUserSqlAsync(fixture, "UPDATE channel_bindings SET allow_memory_lookups=FALSE, multi_user=FALSE, disabled_tools='{}' WHERE id=@binding",
                    ("binding", bindingId));
                Assert.Empty(await ToolExclusionsAsync(fixture, fixture.ConversationId));
                var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteMultiUserSqlAsync(fixture,
                    "UPDATE channel_bindings SET allow_memory_lookups=TRUE WHERE id=@binding", ("binding", bindingId)));
                Assert.Equal("channel_bindings_memory_lookups_multi_user", refused.ConstraintName);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A refused lookup sends nothing anywhere: neither the query for its vector nor a memory to the reranker.
        [PostgreSqlFact]
        public async Task ARefusedLookupAsksNoEmbeddingOrRerankingProvider()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreatePrivateInstanceFixture(schema);
            var cs = fixture.ConnectionString;
            await ConfigureCodexProvider(fixture);
            await ActiveMemoryTestSupport.ConfigureAsync(cs);
            var services = ActiveMemoryTestSupport.Create(cs);
            var wiki = new MemoryWikiStore(cs);
            foreach (var place in new[] { "garden", "pond", "cellar", "well" })
                await wiki.UpsertAsync(fixture.UserId, fixture.AgentId, "home/" + place, place, $"The {place} pump is new.");
            await ActiveMemoryTestSupport.IndexPassagesAsync(services.Store);
            var (embedded, claim) = (services.Embedding.Calls, (await RunWorker.ClaimAsync(cs, TestContext.Current.CancellationToken))!);

            async Task<string> LookUpAsync(RunWorker.RunClaim run)
            {
                var result = "";
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    result = (await request.OrderedToolCallback!(new(new("lookup", MemoryTools.SearchName, """{"query":"garden pump","limit":2}"""), []), token)).Content;
                    return new("thread", "turn", "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteClaimedRunAsync(cs, null, Workspace(fixture), null, run, providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    toolPolicy: new ToolCallPolicyChain([new ChannelToolsPolicy()]), runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100),
                    memoryStore: services.Store, memoryWikiStore: wiki, memoryEditQueue: new MemoryEditQueue(cs));
                return result;
            }

            Assert.Contains("memory lookups are off in this channel", await LookUpAsync(claim with { DisabledToolSet = ChannelToolSwitches.Set(Retrieval) }), StringComparison.Ordinal);
            Assert.Equal((embedded, 0), (services.Embedding.Calls, services.Reranker.Calls));

            // The same lookup where it is allowed asks each of them once.
            await InsertQueuedRunAsync(fixture, "Look again.");
            Assert.Contains("garden pump", await LookUpAsync((await RunWorker.ClaimAsync(cs, TestContext.Current.CancellationToken))!), StringComparison.Ordinal);
            Assert.Equal((embedded + 1, 1), (services.Embedding.Calls, services.Reranker.Calls));
        }

        [PostgreSqlFact]
        public async Task AMultiUserBindingsSubConversationsCannotLookUpMemory()
        {
            var fixture = await CreateFixture();
            try
            {
                var bindingId = Guid.NewGuid();
                var sub = Guid.NewGuid();
                await ExecuteMultiUserSqlAsync(fixture, """
                    INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Forum account',@type,'{}','authenticated',TRUE);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                        conversation_kind,native_scope_id,native_conversation_id,routing_mode,multi_user)
                    VALUES(@binding,@owner,@account,@agent,@conversation,'Forum','group','server','forum','subconversation',TRUE);
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@sub,@owner,@agent,'Forum post');
                    INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,native_available,native_observed_at)
                    VALUES(@owner,@binding,'post-1',TRUE,clock_timestamp());
                    INSERT INTO channel_binding_subconversations(id,owner_user_id,binding_id,agent_id,native_subconversation_id,conversation_id)
                    VALUES(gen_random_uuid(),@owner,@binding,@agent,'post-1',@sub);
                    """, ("account", Guid.NewGuid()), ("binding", bindingId), ("sub", sub));
                Assert.Equal(Retrieval.Append(TaskLedgerTool.Name), await ToolExclusionsAsync(fixture, sub));
                await ExecuteMultiUserSqlAsync(fixture, "UPDATE channel_bindings SET allow_memory_lookups=TRUE WHERE id=@binding", ("binding", bindingId));
                Assert.Equal([TaskLedgerTool.Name], await ToolExclusionsAsync(fixture, sub));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
