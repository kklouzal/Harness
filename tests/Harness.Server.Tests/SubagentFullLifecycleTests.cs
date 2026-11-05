using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public Task DeferredParentWaitsAndResumesOnceWithActualChildSummary() => VerifyFullLifecycle(false);

    [PostgreSqlFact]
    public Task InlineParentWaitsAndResumesOnceWithActualChildSummary() => VerifyFullLifecycle(true);

    private static async Task VerifyFullLifecycle(bool inlineParent)
    {
        await WithStore(async f =>
        {
            await f.Execute("""
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Private parent history: orchestrate the bounded task.');
                """);
            var root = Directory.CreateTempSubdirectory("harness-subagent-lifecycle-").FullName;
            using var wakeSignal = new ConversationWakeSignal();
            try
            {
                var workspaces = TestWorkspaces.Create(root);
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = f.ConnectionString
                }).Build();
                var wakes = new ConversationWakeStore(configuration, wakeSignal);
                var parentClaim = inlineParent ? f.Parent with { ProviderType = ProviderTypes.Codex, ProviderBaseUrl = null } : f.Parent;
                var create = new HarnessToolCall("delegate-once", SubagentTools.CreateName,
                    "{\"title\":\"Bounded review\",\"prompt\":\"Inspect the assigned contract and report verified findings.\"}");
                var wait = new HarnessToolCall("wait-for-child", SubagentTools.WaitName, "{}");
                var parentTurns = 0;
                var parentExecutor = new ChildExecutor(parentClaim.ProviderType, async request =>
                {
                    parentTurns++;
                    Assert.Contains(request.Tools!, tool => tool.Name == SubagentTools.CreateName);
                    if (!inlineParent) return new(null, null, null, null, [create, wait], new(null, null, null), HarnessFinishReason.ToolCalls);
                    var created = await request.OrderedToolCallback!(new(create, []), f.Token);
                    Assert.True(created.Success);
                    var waiting = await request.OrderedToolCallback!(new(wait, []), f.Token);
                    Assert.True(waiting.Success);
                    Assert.Contains("waiting", waiting.Content);
                    return new("parent-thread", "parent-turn", null, null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteLifecycleRun(f, workspaces, parentClaim, parentExecutor, inlineParent, wakes);
                Assert.Equal(1, parentTurns); // Wait returns the worker; it does not poll or consume inference.
                Assert.Equal("succeeded", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
                Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM tool_executions WHERE run_id=@run AND status='succeeded'"));
                var childClaim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(f.ConnectionString));
                Assert.True(childClaim.IsSubagent);
                Assert.NotEqual(f.Parent.ConversationId, childClaim.ConversationId);
                const string summary = "BOUNDARY_VERIFIED_42: inspected cancellation; two invariants verified; no changes required.";
                var childExecutor = new ChildExecutor(childClaim.ProviderType, request =>
                {
                    Assert.Contains(SubagentTools.SystemPrompt, request.Messages[0].Content);
                    Assert.DoesNotContain(request.Messages, message => message.Content?.Contains("Private parent history", StringComparison.Ordinal) == true);
                    Assert.Contains(request.Messages, message => message.Content == "Inspect the assigned contract and report verified findings.");
                    return Task.FromResult(new HarnessTurnResult(null, null, summary, null, [], new(null, null, null), HarnessFinishReason.Completed));
                });
                await ExecuteLifecycleRun(f, workspaces, childClaim, childExecutor, false, wakes);
                await f.Store.SettleAsync(f.Parent.OwnerUserId, childClaim.Id, f.Token);
                await f.Store.ReconcileAsync(f.Token);
                var queued = Assert.IsType<ConversationWakeQueuedRun>(await wakes.TryQueueDueRunAsync(
                    f.Parent.OwnerUserId, f.Parent.ConversationId, f.Parent.ProviderType, null, DateTime.UtcNow, f.Token));
                Assert.Equal(f.Parent.ConversationId, queued.ConversationId);
                Assert.Equal(await f.Scalar("SELECT execution_scope_id FROM runs WHERE id=@run"),
                    await f.Scalar("SELECT execution_scope_id FROM runs WHERE id=@resumed", ("resumed", queued.RunId)));
                var resumedClaim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(f.ConnectionString));
                Assert.Equal(queued.RunId, resumedClaim.Id);
                Assert.False(resumedClaim.IsSubagent);
                if (inlineParent) resumedClaim = resumedClaim with { ProviderType = ProviderTypes.Codex, ProviderBaseUrl = null };
                var resumedTurns = 0;
                var resumedExecutor = new ChildExecutor(resumedClaim.ProviderType, request =>
                {
                    resumedTurns++;
                    Assert.Single(request.Messages, message => message.Content?.Contains(summary, StringComparison.Ordinal) == true);
                    return Task.FromResult(new HarnessTurnResult(inlineParent ? "parent-thread" : null, inlineParent ? "resumed-turn" : null,
                        "Integrated the verified child finding.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                });
                await ExecuteLifecycleRun(f, workspaces, resumedClaim, resumedExecutor, inlineParent, wakes);
                Assert.Equal(1, resumedTurns);
                await f.Store.ReconcileAsync(f.Token);
                Assert.Null(await wakes.PeekDueAsync(DateTime.UtcNow, f.Token));
                Assert.Equal(1L, await f.WakeCount(childClaim.Id));
                Assert.False(await f.HasOutstanding(resumedClaim));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    [PostgreSqlFact]
    public Task ChildQuestionBecomesParentBlockedReportWithoutInteractiveQuestionState() => VerifyChildQuestion(false);

    [PostgreSqlFact]
    public Task InlineChildQuestionBecomesParentBlockedReportWithoutInteractiveQuestionState() => VerifyChildQuestion(true);

    private static async Task VerifyChildQuestion(bool inline)
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(f.ConnectionString));
            Assert.Equal(child.Id, claim.Id);
            if (inline) claim = claim with { ProviderType = ProviderTypes.Codex, ProviderBaseUrl = null };
            var root = Directory.CreateTempSubdirectory("harness-subagent-question-").FullName;
            try
            {
                var turns = 0;
                var executor = new ChildExecutor(claim.ProviderType, async request =>
                {
                    turns++;
                    var question = new HarnessToolCall("clarify", AskUserTool.Name,
                        "{\"prompt\":\"Which contract applies?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}");
                    if (!inline) return new(null, null, null, null, [question], new(null, null, null), HarnessFinishReason.ToolCalls);
                    Assert.True((await request.OrderedToolCallback!(new(question, []), f.Token)).Success);
                    return new("question-thread", "question-turn", null, null, [], new(null, null, null), HarnessFinishReason.Completed);
                });
                await ExecuteLifecycleRun(f, TestWorkspaces.Create(root), claim, executor, inline, null);
                Assert.Equal(1, turns);
                Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM pending_user_questions WHERE owner_user_id=@owner"));
                await f.Store.SettleAsync(f.Parent.OwnerUserId, claim.Id, f.Token);
                await f.Store.ReconcileAsync(f.Token);
                using var result = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token));
                var summary = Assert.Single(result.RootElement.GetProperty("subagents").EnumerateArray()).GetProperty("summary").GetString();
                Assert.Contains("Subagent blocked", summary);
                Assert.Contains("Which contract applies?", summary);
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    [PostgreSqlFact]
    public async Task NonterminalWaitIsRejectedBeforeExecutingTheFollowingCreation()
    {
        await WithStore(async f =>
        {
            await f.Execute("INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Delegate a bounded review.');");
            var root = Directory.CreateTempSubdirectory("harness-subagent-wait-order-").FullName;
            try
            {
                var turns = 0;
                var executor = new ChildExecutor(f.Parent.ProviderType, request =>
                {
                    turns++;
                    if (turns == 1) return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                        [new("misordered-wait", SubagentTools.WaitName, "{}"),
                         new("valid-create", SubagentTools.CreateName, "{\"title\":\"Review\",\"prompt\":\"Inspect one boundary.\"}")],
                        new(null, null, null), HarnessFinishReason.ToolCalls));
                    Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                        && message.Content!.Contains("must be the final tool", StringComparison.Ordinal));
                    return Task.FromResult(new HarnessTurnResult(null, null, "Delegated review is queued.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                });
                await ExecuteLifecycleRun(f, TestWorkspaces.Create(root), f.Parent, executor, false, null);
                Assert.Equal(2, turns);
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE parent_run_id=@run"));
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM tool_executions WHERE run_id=@run AND status='malformed_arguments'"));
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM tool_executions WHERE run_id=@run AND status='succeeded'"));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    [PostgreSqlFact]
    public async Task ParentWaitWithoutOutstandingWorkReturnsToolErrorAndContinues()
    {
        await WithStore(async f =>
        {
            await f.Execute("INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Work independently.');");
            var root = Directory.CreateTempSubdirectory("harness-subagent-no-wait-").FullName;
            try
            {
                var turns = 0;
                var executor = new ChildExecutor(f.Parent.ProviderType, request =>
                {
                    turns++;
                    if (turns == 1) return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                        [new("empty-wait", SubagentTools.WaitName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    Assert.Contains(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult
                        && message.Content!.Contains("No outstanding subagents", StringComparison.Ordinal));
                    return Task.FromResult(new HarnessTurnResult(null, null, "Completed independent work.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                });
                await ExecuteLifecycleRun(f, TestWorkspaces.Create(root), f.Parent, executor, false, null);
                Assert.Equal(2, turns);
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM tool_executions WHERE run_id=@run AND status='execution_failed'"));
                Assert.Equal("succeeded", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    [PostgreSqlFact]
    public async Task ExpiredQueuedChildCannotBeClaimedAndReportsItsDeadlineWithoutExecution()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Execute("UPDATE subagent_tasks SET created_at=clock_timestamp()-interval '2 hours' WHERE id=@child", ("child", child.Id));
            Assert.Null(await RunWorker.ClaimAsync(f.ConnectionString, f.Token));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", child.Id)));
            Assert.Equal(DBNull.Value, await f.Scalar("SELECT started_at FROM runs WHERE id=@child", ("child", child.Id)));
            Assert.Contains("one-hour", (string)(await f.Scalar("SELECT cancellation_reason FROM subagent_tasks WHERE id=@child", ("child", child.Id)))!);
            Assert.Equal(1L, await f.WakeCount(child.Id));
            using var status = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), child.Id, f.Token));
            var report = Assert.Single(status.RootElement.GetProperty("subagents").EnumerateArray());
            Assert.Equal("cancelled", report.GetProperty("status").GetString());
            Assert.Contains("one-hour", report.GetProperty("summary").GetString());
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM messages WHERE run_id=@child", ("child", child.Id)));
        });
    }

    [PostgreSqlFact]
    public async Task ChildConversationRejectsUserTurnsBeforeAndAfterCompletion()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = f.ConnectionString
            }).Build();
            using var runWake = new RunWorkerWakeSignal();
            using var broadcast = new AssistantDeltaBroadcaster();
            // Child read-only admission precedes provider capability checks.
            var admission = new ConversationTurnAdmissionService(configuration,
                new ProviderPluginDescriptorCatalog([new ChildContextMetricsPlugin(f.Parent.ProviderType)]), runWake, broadcast);
            var pending = await admission.AdmitAsync(f.Parent.OwnerUserId, child.Conversation,
                "Start unrelated work", "child-user-attempt", null, f.Token);
            Assert.Equal(ConversationTurnAdmissionStatus.SubagentReadOnly, pending.Status);
            await f.Finish(child, "succeeded", "The bounded task is complete.");
            var completed = await admission.AdmitAsync(f.Parent.OwnerUserId, child.Conversation,
                "Restart unrelated work", "child-user-retry", null, f.Token);
            Assert.Equal(ConversationTurnAdmissionStatus.SubagentReadOnly, completed.Status);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM runs WHERE conversation_id=@child_conversation", ("child_conversation", child.Conversation)));
            Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM messages WHERE conversation_id=@child_conversation", ("child_conversation", child.Conversation)));
        });
    }

    private static Task ExecuteLifecycleRun(Fixture fixture, WorkspaceSettings workspaces, RunWorker.RunClaim claim,
        ChildExecutor executor, bool inline, ConversationWakeStore? wakes) =>
        RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, workspaces, claim, executor,
            inline ? null : new ChildMetrics(requireScoped: claim.IsSubagent),
            inline ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution : ProviderCapabilities.DeferredToolExecution,
            cancellationToken: fixture.Token, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(16),
            providerNativeContinuation: inline ? new ChildNativeScope() : null,
            conversationWakeStore: wakes, contextStatusService: new(new()), subagents: fixture.Store);
}
