using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task<bool> LoadMultiUserAsync(Fixture fixture, Guid? runId)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return await MultiUserChannel.LoadAsync(connection, null, fixture.UserId, fixture.ConversationId, runId,
            TestContext.Current.CancellationToken);
    }

    private static async Task ExecuteMultiUserSqlAsync(Fixture fixture, string sql, params (string Name, Guid Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("agent", fixture.AgentId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("type", CloakChannelAdapter.Type);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerMultiUserCases
    {
        // The multi-user channel block is decided at claim and kept for the whole run: toggling the
        // binding mid-turn changes neither the prompt sent nor the native-continuation save check.
        [PostgreSqlFact]
        public async Task MultiUserPromptBlockIsFrozenAtClaimAndAbsentForSubagentChildren()
        {
            var fixture = await CreateFixture();
            try
            {
                var token = TestContext.Current.CancellationToken;
                await ConfigureCodexProvider(fixture);
                var bindingId = Guid.NewGuid();
                await ExecuteMultiUserSqlAsync(fixture, """
                    INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                    VALUES(@account,@owner,'Multi-user account',@type,'{}','authenticated',TRUE);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,
                        conversation_kind,native_scope_id,native_conversation_id,multi_user)
                    VALUES(@binding,@owner,@account,@agent,@conversation,'Multi-user room','group','server','room',TRUE);
                    """, ("account", Guid.NewGuid()), ("binding", bindingId));
                Assert.True(await LoadMultiUserAsync(fixture, null));
                // Before its claim a run has no decision of its own.
                Assert.False(await LoadMultiUserAsync(fixture, fixture.RunId));

                HarnessTurnRequest? captured = null;
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    captured = request;
                    started.SetResult();
                    await release.Task.WaitAsync(cancellationToken);
                    return new HarnessTurnResult(
                        "thread-multi-user", "turn-multi-user", "answer", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Native run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString, token))!;
                Assert.Equal(fixture.RunId, claim.Id);
                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                var instruction = captured!.Messages[0];
                Assert.Equal(HarnessMessageKind.Instruction, instruction.Kind);
                Assert.Contains("Exact system prompt\n\n" + MultiUserChannel.PromptBlock, instruction.Content, StringComparison.Ordinal);

                await ExecuteMultiUserSqlAsync(fixture, "UPDATE channel_bindings SET multi_user=FALSE WHERE id=@binding", ("binding", bindingId));
                Assert.True(await LoadMultiUserAsync(fixture, claim.Id));
                Assert.False(await LoadMultiUserAsync(fixture, null));
                release.SetResult();
                await execution;

                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var query = new NpgsqlCommand("""
                        SELECT scope.provider_continuation_id, r.status, r.multi_user_channel
                        FROM runs r JOIN execution_scopes scope ON scope.id=r.execution_scope_id WHERE r.id=@run
                        """, connection);
                    query.Parameters.AddWithValue("run", claim.Id);
                    await using var reader = await query.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(("thread-multi-user", "succeeded", true),
                        (reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
                }

                // A subagent child of a multi-user conversation receives no channel messages:
                // it is never bound, so its run records no block.
                await ExecuteMultiUserSqlAsync(fixture, "UPDATE channel_bindings SET multi_user=TRUE WHERE id=@binding", ("binding", bindingId));
                var child = Guid.NewGuid();
                var childRun = Guid.NewGuid();
                await ExecuteMultiUserSqlAsync(fixture, """
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@child,@owner,@agent,'Multi-user child');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@child_run,@owner,@child,'queued');
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        VALUES(gen_random_uuid(),@owner,@child,@child_run,0,'user','Delegated work.');
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,requested_at,completed_at,exit_code)
                        SELECT @tool,@owner,@agent,@conversation,@parent,10,10,'delegate',gen_random_uuid(),
                            'subagent_create','{}','subagent_create','succeeded',at,at,0 FROM (SELECT clock_timestamp() AS at) now;
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@child_run,@owner,@conversation,@conversation,@child,'task-1','Multi-user child',@tool);
                    INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,
                        child_conversation_id,member_id)
                        SELECT @child_run,@owner,@conversation,@parent,execution_scope_id,@child,@child_run
                        FROM runs WHERE id=@parent;
                    """, ("child", child), ("child_run", childRun), ("tool", Guid.NewGuid()), ("parent", claim.Id));
                var childClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString, token))!;
                Assert.Equal(childRun, childClaim.Id);
                Assert.True(childClaim.IsSubagent);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    Assert.False(await MultiUserChannel.LoadAsync(connection, null, fixture.UserId, child, childRun, token));
                    Assert.False(await MultiUserChannel.LoadAsync(connection, null, fixture.UserId, child, null, token));
                }
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, childRun, "Fixture child is not executed.");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A multi-user run's status frame carries the no-echo rule; the same run outside multi-user mode does not.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AMultiUserRunsStatusFrameCarriesTheNoEchoRule(bool multiUser)
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                // The run's own decision, as a multi-user binding makes it at claim (MultiUserChannel.LoadAsync).
                await ExecuteMultiUserSqlAsync(fixture,
                    $"UPDATE runs SET multi_user_channel={(multiUser ? "TRUE" : "FALSE")} WHERE id=@run", ("run", claim.Id));

                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: StatusRunExecutor(observed), providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                    runtimeContextStatusService: new RuntimeContextStatusService(),
                    providerRuntimeSystemMessage: new RuntimeStatusCapability(true));

                var frame = Assert.Single(observed[0].Messages, message => message.Kind == HarnessMessageKind.RuntimeInstruction
                    && message.Content!.Contains(StatusMarker, StringComparison.Ordinal));
                Assert.Equal(multiUser, frame.Content!.Contains(MultiUserChannel.FrameRule, StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
