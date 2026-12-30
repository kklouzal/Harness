using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task CreationInheritsAgentAndProviderWithoutCopyingTranscriptAndRejectsNesting()
    {
        await WithStore(async f =>
        {
            await f.Execute("INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Private parent history');");
            var child = await f.Create();
            Assert.Equal("boundary-audit-1", child.Handle);
            await using var connection = await f.Open();
            await using var command = new NpgsqlCommand("""
                SELECT c.agent_id,r.provider_id,r.provider_model,r.provider_configuration::text,
                    (SELECT count(*) FROM messages WHERE run_id=r.id),
                    (SELECT content FROM messages WHERE run_id=r.id),r.execution_scope_id<>p.execution_scope_id
                FROM runs r JOIN conversations c ON c.id=r.conversation_id JOIN runs p ON p.id=@parent
                WHERE r.id=@child;
                """, connection);
            command.Parameters.AddWithValue("parent", f.Parent.Id);
            command.Parameters.AddWithValue("child", child.Id);
            await using (var reader = await command.ExecuteReaderAsync(f.Token))
            {
                Assert.True(await reader.ReadAsync(f.Token));
                Assert.Equal(f.Parent.AgentId, reader.GetGuid(0)); // Workspace authority is the same agent identity.
                Assert.Equal(f.Parent.ProviderId, reader.GetGuid(1));
                Assert.Equal(f.Parent.ProviderModel, reader.GetString(2));
                Assert.Equal(1L, reader.GetInt64(4));
                // The task prompt is the first message exactly: no scheduler preamble.
                Assert.Equal("Inspect the assigned boundary and report evidence.", reader.GetString(5));
                Assert.True(reader.GetBoolean(6)); // Provider continuation stays isolated.
            }
            var nested = await f.Running(child);
            var tool = await f.Tool(nested);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.CreateAsync(nested, tool,
                SubagentTestSupport.CreateArguments("Nested", "Not allowed"), null, f.Token));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner"));
        });
    }

    [PostgreSqlFact]
    public async Task ReasoningEffortIsValidatedAgainstTheProviderAndFixedForTheMember()
    {
        await WithStore(async f =>
        {
            string[] efforts = ["low", "high"];
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SubagentTestSupport.CreateAsync(f.Store, f.ConnectionString,
                f.Parent, Guid.NewGuid(), "Effort", "Work.", f.Token, efforts, "medium"));
            Assert.Contains("low, high", refused.Message, StringComparison.Ordinal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => SubagentTestSupport.CreateAsync(f.Store, f.ConnectionString,
                f.Parent, Guid.NewGuid(), "Effort", "Work.", f.Token, null, "high"));
            var (conversation, _) = await SubagentTestSupport.CreateAsync(f.Store, f.ConnectionString, f.Parent, await f.Tool(f.Parent),
                "Effort", "Work.", f.Token, efforts, "HIGH");
            Assert.Equal("high", await f.Scalar("SELECT reasoning_effort FROM conversations WHERE id=@c", ("c", conversation)));
            var run = (await f.Activate(conversation))!;
            Assert.Equal("high", await f.Scalar("SELECT provider_reasoning_effort FROM runs WHERE id=@r", ("r", run.Id)));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner"));
        });
    }

    // A create repeating one this agent already made (same title and task) while that member is still on it is refused,
    // naming the member (release verification: gemma4 re-created a member seven times to "do it in one turn"). Another task,
    // or the same one after the member reported, creates a new member.
    [PostgreSqlFact]
    public async Task ACreateRepeatingAMembersTaskWhileItIsStillOnItIsRefused()
    {
        await WithStore(async f =>
        {
            var first = await f.Create("Parser fix", "Fix the parser.");
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Create("Parser fix", "Fix the parser."));
            Assert.Contains($"{first.Handle} already has this title and task", refused.Message, StringComparison.Ordinal);
            Assert.Contains("nothing was created", refused.Message, StringComparison.Ordinal);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner"));
            // A queued member (its start not admitted yet) is still on it too.
            var (_, queued) = await f.CreateQueued("Queued audit");
            var again = await Assert.ThrowsAsync<InvalidOperationException>(() => f.CreateQueued("Queued audit"));
            Assert.Contains(queued, again.Message, StringComparison.Ordinal);
            var other = await f.Create("Parser fix", "Fix the lexer.");
            Assert.NotEqual(first.Handle, other.Handle);
            await f.Complete(first, "Fixed.");
            await f.Store.ReconcileAsync(f.Token);
            var after = await f.Create("Parser fix", "Fix the parser.");
            Assert.NotEqual(first.Handle, after.Handle);
            Assert.Equal(4L, await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner"));
        });
    }

    [PostgreSqlFact]
    public async Task FailedToolPersistenceRollsBackCreationAndCreationsBeyondTheActiveLimitQueue()
    {
        const int limit = 4;
        await WithSettings($"active_children_per_agent={limit}", async f =>
        {
            await Assert.ThrowsAsync<PostgresException>(() => f.Store.CreateAsync(f.Parent, Guid.NewGuid(),
                SubagentTestSupport.CreateArguments("Invalid tool", "Must roll back"), null, f.Token));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner"));
            var members = new List<Guid>();
            for (var i = 0; i < limit + 2; i++) members.Add((await f.CreateQueued($"Part {i}")).Conversation);
            var started = new List<Child>();
            foreach (var conversation in members)
                if (await f.Activate(conversation) is { } child) started.Add(child);
            Assert.Equal(limit, started.Count);
            Assert.Equal((long)limit, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.AutonomousWakes(members[^1])); // Held, not polled, until a slot frees.
            await f.Complete(started[0], "First part done.");
            Assert.Equal(1L, await f.AutonomousWakes(members[limit]));
            Assert.NotNull(await f.Activate(members[limit]));
            Assert.Null(await f.Activate(members[limit + 1]));
        });
    }

    // The provider's places decide then (RunProviderPlaces): no subagent waits for another of its team.
    [PostgreSqlFact]
    public async Task AutomaticLimitsActivateEveryCreationAndHoldNoWake()
    {
        await WithStore(async f =>
        {
            var members = new List<Child>();
            for (var i = 0; i < 12; i++)
            {
                var (conversation, _) = await f.CreateQueued($"Part {i}");
                Assert.Equal(1L, await f.AutonomousWakes(conversation));
                members.Add(Assert.IsType<Child>(await f.Activate(conversation)));
            }
            Assert.Equal(12L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner AND settled_at IS NULL"));
        });
    }

    [PostgreSqlFact]
    public async Task CreationsPerRunAreBounded()
    {
        await WithStore(async f =>
        {
            await f.Execute("UPDATE subagent_settings SET creations_per_run=2");
            try
            {
                await f.CreateQueued("One");
                await f.CreateQueued("Two");
                var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.CreateQueued("Three"));
                Assert.Contains("at most 2", refused.Message, StringComparison.Ordinal);
                await f.NextParentRun();
                await f.CreateQueued("Three"); // A new parent run delegates again.
            }
            finally { await f.Execute("UPDATE subagent_settings SET creations_per_run=32"); }
        });
    }

    [PostgreSqlFact]
    public async Task CompletionIsReportedOnlyAfterSettlementAndStatusAtomicallyAcknowledgesIt()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Changed parser.cs; 12 tests passed. No open items.");
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(0L, await f.WakeCount(child.Id));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(1L, await f.WakeCount(child.Id));
            Assert.Contains($"Subagent: {child.Handle}\nStatus: finished", (string)(await f.Scalar(
                "SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child.Id)))!);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Store.StatusAsync(f.Parent, Guid.NewGuid(), null, f.Token));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE owner_user_id=@owner AND kind='subagent' AND delivered_at IS NOT NULL"));
            var listed = Assert.Single((await f.Status()).EnumerateArray());
            Assert.Equal("finished", listed.GetProperty("state").GetString());
            Assert.Contains("12 tests passed", listed.GetProperty("report").GetString());
            Assert.False(Assert.Single((await f.Status()).EnumerateArray()).TryGetProperty("report", out _));
            Assert.Contains("12 tests passed", Assert.Single((await f.Status(child.Handle)).EnumerateArray()).GetProperty("report").GetString());
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE owner_user_id=@owner AND kind='subagent' AND delivery_kind='observed' AND delivered_at IS NOT NULL"));
            Assert.Equal("unknown", Assert.Single((await f.Status("nobody-9")).EnumerateArray()).GetProperty("state").GetString());
        });
    }

    // Status observation locks the reports it marks observed in the wake lock order (ConversationWakeStore
    // .LockConversationRunsAndWakesAsync) before marking any. The reports are made due in the
    // order opposite to their ids and rewritten in id order, so neither a scan nor id order meets them in delivery order.
    [PostgreSqlFact]
    public async Task StatusObservationLocksReportsInTheWakeLockOrder()
    {
        await WithStore(async f =>
        {
            for (var index = 0; index < 3; index++)
            {
                var child = await f.Create($"Report {index}");
                await f.Finish(child, "succeeded", $"Report {index}.");
                await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            }
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var ids = (Guid[])(await f.Scalar("SELECT array_agg(id ORDER BY id) FROM conversation_wakes WHERE owner_user_id=@owner AND kind='subagent'"))!;
            Assert.Equal(3, ids.Length);
            for (var index = 0; index < ids.Length; index++)
                await f.Execute("UPDATE conversation_wakes SET wake_at=created_at - make_interval(hours => @hours) WHERE id=@id",
                    ("id", ids[index]), ("hours", index + 1));
            var tool = await f.Tool(f.Parent);
            await LockOrderAssertions.WaitsInLockOrderAsync(f.ConnectionString, "conversation_wakes", [ids[2], ids[1], ids[0]], "observed",
                () => f.Store.StatusAsync(f.Parent, tool, null, f.Token), column: "delivery_kind");
        });
    }

    [PostgreSqlFact]
    public async Task ParentCancellationIsSilentSignalsTheWorkerAndWaitsForCleanup()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            using var registration = f.Cancellation.Register(child.Id, f.Token);
            using (var result = JsonDocument.Parse(await f.Store.CancelAsync(f.Parent, await f.Tool(f.Parent), [child.Handle, "nobody-9"], f.Token)))
            {
                Assert.Equal("cancelled", result.RootElement.GetProperty(child.Handle).GetString());
                Assert.Equal("unknown", result.RootElement.GetProperty("nobody-9").GetString());
            }
            Assert.True(registration.Token.IsCancellationRequested);
            await f.Store.ReconcileAsync(f.Token);
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            // The parent cancelled it, so no report wakes the parent; the activation is still reported (settled).
            Assert.Equal(0L, await f.WakeCount(child.Id));
            Assert.NotEqual(DBNull.Value, await f.Scalar("SELECT reported_at FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
            Assert.Equal("cancelled", await f.State(child.Handle));
            using var again = JsonDocument.Parse(await f.Store.CancelAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token));
            Assert.Equal("not_active", again.RootElement.GetProperty(child.Handle).GetString());
        });
    }

    [PostgreSqlFact]
    public async Task CancellingAQueuedMemberRemovesItsPendingStart()
    {
        await WithStore(async f =>
        {
            var (conversation, handle) = await f.CreateQueued();
            Assert.Equal("queued", await f.State(handle));
            using var result = JsonDocument.Parse(await f.Store.CancelAsync(f.Parent, await f.Tool(f.Parent), [handle], f.Token));
            Assert.Equal("cancelled", result.RootElement.GetProperty(handle).GetString());
            Assert.Null(await f.Activate(conversation));
            Assert.Equal("cancelled", await f.State(handle));
        });
    }

    [PostgreSqlFact]
    public async Task ParentRunCancellationCancelsQueuedChildrenAndRecoveryPreservesBoundedFailureEvidence()
    {
        await WithStore(async f =>
        {
            var queued = await f.Create("Queued work");
            var failed = await f.Create("Failed work");
            await f.Finish(failed, "failed", new string('x', 9_000));
            await f.Execute("UPDATE runs SET error='Provider connection failed' WHERE id=@child", ("child", failed.Id));
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run");
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", queued.Id)));
            Assert.Equal(1L, await f.WakeCount(queued.Id));
            Assert.Equal(0L, await f.WakeCount(failed.Id));
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var content = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", failed.Id)))!;
            Assert.Contains("Provider connection failed", content);
            // Reports are not cut (2026-12-29): the failed child's whole text follows the error.
            Assert.EndsWith("\n\n" + new string('x', 9_000), content, StringComparison.Ordinal);
        });
    }

    [PostgreSqlFact]
    public async Task ParentDeletionRemovesHiddenChildConversationsAndTheirState()
    {
        await WithStore(async f =>
        {
            await f.Create();
            await f.Execute("DELETE FROM conversations WHERE id=@conversation AND owner_user_id=@owner");
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_members WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM runs WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_messages WHERE owner_user_id=@owner"));
        });
    }

    [PostgreSqlFact]
    public async Task CleanupFailureNotifiesParentWithoutReleasingQuarantinedCapacity()
    {
        const int limit = 4;
        await WithSettings($"active_children_per_agent={limit}", async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Prepared the bounded result before foreground cleanup failed.");
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(DBNull.Value, await f.Scalar("SELECT settled_at FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child.Id)))!;
            Assert.Contains("Status: cleanup_failed", report);
            Assert.Contains("quarantined", report);
            Assert.Contains("do not assume its processes stopped", report);
            for (var index = 1; index < limit; index++) await f.Create($"Fill {index}");
            var (waiting, _) = await f.CreateQueued("Over the limit");
            Assert.Null(await f.Activate(waiting)); // The quarantined child still holds its slot.
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.NotEqual(DBNull.Value, await f.Scalar("SELECT settled_at FROM subagent_tasks WHERE id=@child", ("child", child.Id)));
            Assert.Equal(1L, await f.WakeCount(child.Id));
            Assert.NotNull(await f.Activate(waiting)); // Successful runtime recovery releases the quarantined capacity.
        });
    }

    // A task whose processes are known to be gone (it used no execution environment, or that was proved stopped) only lacks
    // its recorded settlement: the parent is not told to doubt that its processes stopped.
    [PostgreSqlFact]
    public async Task AnUnrecordedSettlementOfAStoppedTaskDoesNotClaimItsProcessesMayRun()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "succeeded", "Done before its settlement failed.");
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token, stopped: true);
            await f.Store.ReconcileAsync(f.Token);
            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child.Id)))!;
            Assert.Contains("Status: cleanup_failed", report);
            Assert.Contains("nothing of this task is still running", report, StringComparison.Ordinal);
            Assert.DoesNotContain("do not assume its processes stopped", report, StringComparison.Ordinal);
        });
    }

    [PostgreSqlFact]
    public async Task RecoveryBeforeReportingDoesNotPublishAnObsoleteQuarantineWarning()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Finish(child, "failed", "Partial work completed before cleanup failed.");
            await f.Execute("UPDATE runs SET error='Original execution failure' WHERE id=@child", ("child", child.Id));
            Assert.True(await RunWorker.TryRecordCleanupFailureAsync(f.ConnectionString, f.Parent.OwnerUserId, child.Id,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, f.Token));
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var report = (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child.Id)))!;
            Assert.Contains("Status: failed", report);
            Assert.Contains("Original execution failure", report);
            Assert.Contains("Foreground execution recovery completed", report);
            Assert.DoesNotContain("quarantined", report);
        });
    }

    // One statement deletes the parent and its children here. A trigger that removed a child this statement
    // had yet to reach failed the whole deletion with 27000, so the seq scan puts each parent before its children.
    [PostgreSqlTheory]
    [InlineData("DELETE FROM agents WHERE id=@agent")]
    [InlineData("DELETE FROM conversations WHERE owner_user_id=@owner")]
    [InlineData("DELETE FROM users WHERE id=@owner")]
    public async Task DeletingAParentAndItsChildrenInOneStatementIsNotRefused(string deletion)
    {
        await WithStore(async f =>
        {
            for (var i = 0; i < 3; i++) await f.Create($"Child {i}");
            await using (var owner = await OwnerDb.BeginAsync(f.ConnectionString, f.Parent.OwnerUserId, f.Token))
            {
                await using (var plan = new NpgsqlCommand("SET LOCAL enable_indexscan=off; SET LOCAL enable_indexonlyscan=off; SET LOCAL enable_bitmapscan=off;", owner.Connection, owner.Transaction))
                    await plan.ExecuteNonQueryAsync(f.Token);
                await using var delete = new NpgsqlCommand(deletion, owner.Connection, owner.Transaction);
                delete.Parameters.AddWithValue("owner", f.Parent.OwnerUserId);
                delete.Parameters.AddWithValue("agent", f.Parent.AgentId);
                Assert.Equal(1 + (deletion.Contains("conversations", StringComparison.Ordinal) ? 3 : 0), await delete.ExecuteNonQueryAsync(f.Token));
                await owner.CommitAsync(f.Token);
            }
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversations WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE owner_user_id=@owner"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM runs WHERE owner_user_id=@owner"));
        });
    }

    // connectionString: a private schema (IsolatedSchema) for tests that run SubagentWorker, which visits every account.
    private static async Task WithStore(Func<Fixture, Task> test, string? connectionString = null, SubagentWakeSignal? wake = null,
        IOwnerRuntimes? owners = null)
    {
        var cs = connectionString ?? PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"subagent-{Guid.NewGuid():N}", "Subagent test");
        var owner = await TestDatabase.InitializeAsync(configuration);
        using var cancellation = new RunCancellationCoordinator();
        using var conversationWake = new ConversationWakeSignal();
        using var broadcaster = new AssistantDeltaBroadcaster();
        using var jobWake = new ExecJobWakeSignal();
        using var jobCancellation = new ExecJobCancellationCoordinator();
        var workspace = Directory.CreateTempSubdirectory("harness-subagent-store-").FullName;
        var token = TestContext.Current.CancellationToken;
        try
        {
            var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, token))!;
            var parent = new RunWorker.RunClaim(Guid.NewGuid(), owner.Id, Guid.NewGuid(), provider.Id,
                provider.Name, provider.Type, provider.BaseUrl, provider.Model, null, provider.RequestTimeout, AgentId: Guid.NewGuid());
            // The job store retirement cancels through, with the completion notices it enqueues.
            var execJobs = new ExecJobStore(configuration, TestWorkspaces.Create(workspace).AgentRoots(), jobWake, broadcaster, jobCancellation,
                new ConversationWakeStore(configuration, conversationWake), conversationWake);
            var fixture = new Fixture(cs, configuration, parent,
                new SubagentStore(configuration, cancellation, conversationWake, broadcaster, execJobs, wake, owners),
                cancellation, broadcaster, token, wake)
            { JobCancellation = jobCancellation };
            await fixture.Execute("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Delegator','Original instructions');
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                    VALUES(@conversation,@owner,@agent,'Parent',@provider,@model);
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                    SELECT @run,@owner,@conversation,'running',clock_timestamp(),id,name,type,base_url,model,request_timeout_seconds,'{}'::jsonb
                    FROM providers WHERE id=@provider;
                """, ("provider", provider.Id), ("model", provider.Model));
            // No provider adapter or provider client exists in this fixture: lifecycle operations cannot spend inference calls.
            await test(fixture);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }

    // A member's activation: Id is its run (and activation) id.
    private sealed record Child(Guid Id, Guid Conversation, string Handle = "");

    private sealed partial class Fixture(string cs, Microsoft.Extensions.Configuration.IConfiguration configuration,
        RunWorker.RunClaim parent, SubagentStore store, RunCancellationCoordinator cancellation, AssistantDeltaBroadcaster broadcaster,
        CancellationToken token, SubagentWakeSignal? wake = null)
    {
        internal string ConnectionString => cs;
        internal Microsoft.Extensions.Configuration.IConfiguration Configuration => configuration;
        internal RunWorker.RunClaim Parent { get; set; } = parent;
        internal SubagentStore Store => store;
        internal RunCancellationCoordinator Cancellation => cancellation;
        internal AssistantDeltaBroadcaster Broadcaster => broadcaster;
        internal CancellationToken Token => token;
        internal ExecJobCancellationCoordinator JobCancellation { get; init; } = null!;
        private int toolSequence;

        internal async Task<NpgsqlConnection> Open()
        {
            var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            return connection;
        }

        internal async Task<object?> Scalar(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = await Open();
            await using var command = Command(connection, sql, values);
            return await command.ExecuteScalarAsync(token);
        }

        internal async Task Execute(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = await Open();
            await using var command = Command(connection, sql, values);
            await command.ExecuteNonQueryAsync(token);
        }

        private NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Parent.OwnerUserId);
            command.Parameters.AddWithValue("run", Parent.Id);
            command.Parameters.AddWithValue("conversation", Parent.ConversationId);
            command.Parameters.AddWithValue("agent", Parent.AgentId);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return command;
        }

        internal async Task<Guid> Tool(RunWorker.RunClaim claim, string name = "subagent")
        {
            var id = Guid.NewGuid();
            await Execute("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,command,status,requested_at,started_at)
                VALUES(@tool,@owner,@agent,@target_conversation,@target_run,@sequence,@sequence,@call,@name,'running',clock_timestamp(),clock_timestamp());
                """, ("tool", id), ("target_conversation", claim.ConversationId), ("target_run", claim.Id),
                ("sequence", ++toolSequence), ("call", id.ToString()), ("name", name));
            return id;
        }

        // A member and its first activation (admitted as the wake scheduler admits it).
        internal async Task<Child> Create(string title = "Boundary audit", string prompt = "Inspect the assigned boundary and report evidence.")
        {
            var started = await SubagentTestSupport.CreateAndStartAsync(store, configuration, cs, Parent, await Tool(Parent), title, prompt, token, wake);
            return new(started.RunId, started.ConversationId, started.Handle);
        }

        // A member whose start has not been admitted yet.
        internal async Task<(Guid Conversation, string Handle)> CreateQueued(string title = "Queued audit") =>
            await SubagentTestSupport.CreateAsync(store, cs, Parent, await Tool(Parent), title, "Wait for a free slot, then report.", token);

        internal async Task<Child?> Activate(Guid conversation)
        {
            var run = await SubagentTestSupport.ActivateAsync(configuration, Parent.OwnerUserId, conversation, Parent.ProviderType, token, wake);
            return run is { } id ? new(id, conversation) : null;
        }

        internal async Task Finish(Child child, string status, string summary)
        {
            await Execute("""
                UPDATE runs SET status=@status,started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE id=@child;
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@child_conversation,@child,1,'assistant',@summary);
                """, ("status", status), ("child", child.Id), ("child_conversation", child.Conversation), ("summary", summary));
        }

        // Finish, settle and report an activation.
        internal async Task Complete(Child child, string summary, string status = "succeeded")
        {
            await Finish(child, status, summary);
            await store.SettleAsync(Parent.OwnerUserId, child.Id, token);
            await store.ReconcileAsync(token);
        }

        // The claim of a running member activation, as RunWorker claims it.
        internal async Task<RunWorker.RunClaim> Running(Child child)
        {
            await Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", child.Id));
            return Parent with { Id = child.Id, ConversationId = child.Conversation, ParentConversationId = Parent.ConversationId };
        }

        // Ends the parent's current run and starts the next one, as a wake or the user would.
        internal async Task NextParentRun()
        {
            var next = Guid.NewGuid();
            await Execute("""
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run AND status='running';
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                    SELECT @next,owner_user_id,conversation_id,'running',clock_timestamp(),provider_id,provider_name,provider_type,
                        provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration FROM runs WHERE id=@run;
                """, ("next", next));
            Parent = Parent with { Id = next };
        }

        internal async Task<string> Send(RunWorker.RunClaim sender, string to, string message, bool wake = true) =>
            await store.SendAsync(sender, await Tool(sender, "team"), new(SubagentTools.Send, Handles: to.Split(','), Message: message, Wake: wake), token);

        internal async Task<string> Wait(RunWorker.RunClaim waiter, bool all = false, int? timeout = null, params string[] handles) =>
            await store.WaitAsync(waiter, await Tool(waiter, "team"), new(SubagentTools.Wait, Handles: handles.Length == 0 ? null : handles,
                WaitForAll: all, TimeoutMinutes: timeout), token);

        internal async Task<JsonElement> Status(params string[] handles)
        {
            using var document = JsonDocument.Parse(await store.StatusAsync(Parent, await Tool(Parent), handles.Length == 0 ? null : handles, token));
            return document.RootElement.GetProperty("members").Clone();
        }

        internal async Task<string> State(string handle) =>
            (await Status(handle)).EnumerateArray().Single().GetProperty("state").GetString()!;

        internal async Task<long> WakeCount(Guid child) => (long)(await Scalar(
            "SELECT count(*) FROM conversation_wakes WHERE kind='subagent' AND source_id=@child", ("child", child)))!;

        // The wakes due for a conversation that may start or steer its run (ConversationWakeStore.AutonomousWakeSql).
        internal async Task<long> AutonomousWakes(Guid conversation) => (long)(await Scalar($"""
            SELECT count(*) FROM conversation_wakes wake WHERE wake.conversation_id=@target AND wake.delivered_at IS NULL
                AND wake.wake_at <= clock_timestamp() AND {ConversationWakeStore.AutonomousWakeSql};
            """, ("target", conversation)))!;
    }
}
