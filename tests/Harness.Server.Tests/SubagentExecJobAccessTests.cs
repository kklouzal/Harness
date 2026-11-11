using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task ParentCanAccessChildJobsOnlyWithinItsOwnDurableScope()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var childClaim = f.Parent with { Id = child.Id, ConversationId = child.Conversation, ParentConversationId = f.Parent.ConversationId };
            var root = Directory.CreateTempSubdirectory("harness-subagent-jobs-").FullName;
            using var signal = new ExecJobWakeSignal();
            using var broadcast = new AssistantDeltaBroadcaster();
            using var cancellation = new ExecJobCancellationCoordinator();
            try
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = f.ConnectionString
                }).Build();
                var workspaces = TestWorkspaces.Create(root);
                var store = new ExecJobStore(configuration, workspaces.AgentRoots(), signal, broadcast, cancellation);
                var ownJob = await EnqueueJob(f, store, f.Parent);
                var childJob = await EnqueueJob(f, store, childClaim);
                Assert.Equal(f.Parent.ConversationId, await store.ResolveAccessibleConversationAsync(f.Parent, ownJob, f.Token));
                Assert.Equal(child.Conversation, await store.ResolveAccessibleConversationAsync(f.Parent, childJob, f.Token));
                Assert.Equal(child.Conversation, await store.ResolveAccessibleConversationAsync(childClaim, childJob, f.Token));
                Assert.Null(await store.ResolveAccessibleConversationAsync(childClaim, ownJob, f.Token));
                Assert.Null(await store.ResolveAccessibleConversationAsync(f.Parent with { OwnerUserId = Guid.NewGuid() }, childJob, f.Token));
                Assert.Null(await store.ResolveAccessibleConversationAsync(f.Parent with { ConversationId = Guid.NewGuid() }, childJob, f.Token));
                Assert.Null(await store.ResolveAccessibleConversationAsync(f.Parent, Guid.NewGuid(), f.Token));
                var otherScopeRun = Guid.NewGuid();
                await f.Execute("""
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                    INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                        VALUES(@other,@owner,@conversation,'isolated',@other);
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,execution_scope_id)
                        VALUES(@other,@owner,@conversation,'queued',@other);
                    """, ("other", otherScopeRun));
                var otherScope = f.Parent with { Id = otherScopeRun, Isolated = true };
                Assert.Null(await store.ResolveAccessibleConversationAsync(otherScope, childJob, f.Token));
                using (var own = JsonDocument.Parse(JsonSerializer.Serialize(await store.ListProviderPayloadAsync(
                    f.Parent.OwnerUserId, f.Parent.ConversationId, new(20, null, null, null, false), f.Token))))
                    Assert.Equal(ownJob, Assert.Single(own.RootElement.GetProperty("jobs").EnumerateArray()).GetProperty("job_id").GetGuid());
                using (var scoped = JsonDocument.Parse(JsonSerializer.Serialize(await store.ListProviderPayloadAsync(
                    f.Parent.OwnerUserId, f.Parent.ConversationId, new(20, null, null, null, false), f.Token, otherScope))))
                    Assert.Equal(ownJob, Assert.Single(scoped.RootElement.GetProperty("jobs").EnumerateArray()).GetProperty("job_id").GetGuid());

                var path = ExecJobStore.JobOutputPath(child.Conversation, childJob, "stdout.log");
                var directory = ExecJobStore.EnsureJobDirectory(workspaces.EnsureAgentWorkspace(f.Parent.OwnerUserId, f.Parent.AgentId), child.Conversation, childJob);
                await File.WriteAllTextAsync(Path.Combine(directory, "stdout.log"), "Child-owned output", f.Token);
                await f.Execute("UPDATE exec_jobs SET stdout_path=@path WHERE id=@job", ("path", path), ("job", childJob));
                var actualConversation = (await store.ResolveAccessibleConversationAsync(f.Parent, childJob, f.Token))!.Value;
                await store.CancelAsync(f.Parent.OwnerUserId, actualConversation, childJob, f.Token);
                // The completed notice can be delivered to the parent without transferring job/file ownership.
                await f.Execute("""
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at)
                        SELECT gen_random_uuid(),@owner,@conversation,execution_scope_id,'exec_job',@job,'Child job finished',clock_timestamp()
                        FROM runs WHERE id=@run;
                    """, ("job", childJob));
                using (var listed = JsonDocument.Parse(JsonSerializer.Serialize(await store.ListProviderPayloadAsync(
                    f.Parent.OwnerUserId, f.Parent.ConversationId, new(20, null, null, null, false), f.Token, f.Parent))))
                {
                    Assert.Equal(2, listed.RootElement.GetProperty("jobs").GetArrayLength());
                    var item = Assert.Single(listed.RootElement.GetProperty("jobs").EnumerateArray(), item => item.GetProperty("job_id").GetGuid() == childJob);
                    Assert.Equal(path, item.GetProperty("stdout_path").GetString());
                    Assert.NotEqual("not_queued", item.GetProperty("completion_notice_at_read").GetProperty("kind").GetString());
                }
                // A subagent created in a rewound part of the parent's turn is not the parent's:
                // its jobs leave the parent's history while the parent's own visible job stays.
                await f.Execute("""
                    UPDATE tool_executions SET run_sequence=1000
                    WHERE id=(SELECT m.creation_tool_id FROM team_members m JOIN subagent_tasks t ON t.member_id=m.id WHERE t.id=@child);
                    UPDATE runs SET visible_through_sequence=999 WHERE id=@run;
                    """, ("child", child.Id));
                using (var rewound = JsonDocument.Parse(JsonSerializer.Serialize(await store.ListProviderPayloadAsync(
                    f.Parent.OwnerUserId, f.Parent.ConversationId, new(20, null, null, null, false), f.Token, f.Parent))))
                    Assert.Equal(ownJob, Assert.Single(rewound.RootElement.GetProperty("jobs").EnumerateArray()).GetProperty("job_id").GetGuid());
                await f.Execute("UPDATE runs SET visible_through_sequence=NULL WHERE id=@run;");
                using (var status = JsonDocument.Parse(JsonSerializer.Serialize(await store.GetProviderPayloadAsync(
                    f.Parent.OwnerUserId, actualConversation, childJob, f.Token))))
                {
                    Assert.Equal("Child-owned output", status.RootElement.GetProperty("stdout_tail").GetString());
                    Assert.Equal(path, status.RootElement.GetProperty("stdout_path").GetString());
                    Assert.NotEqual("not_queued", status.RootElement.GetProperty("completion_notice_at_read").GetProperty("kind").GetString());
                }
                Assert.Equal("cancelled", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", childJob)));
                Assert.Equal(child.Conversation, await f.Scalar("SELECT conversation_id FROM exec_jobs WHERE id=@job", ("job", childJob)));
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    // exec_status, exec_history and exec_cancel promise "this conversation and scoped children" to every agent that can
    // create members, so a member that created members reaches their jobs as a root does (RunWorker passes its claim).
    [PostgreSqlFact]
    public async Task ADelegatingMemberReachesItsOwnChildrensJobsAndTheRootReachesOnlyItsDirectChildren()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var lead = await f.Create("Lead part");
            var leadClaim = Below(f.Parent, lead, delegates: true);
            await f.Running(lead);
            var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, leadClaim,
                await f.Tool(leadClaim), "Leaf part", "Check one file.", f.Token);
            var leafClaim = Below(leadClaim, new Child(started.RunId, started.ConversationId, started.Handle));
            var root = Directory.CreateTempSubdirectory("harness-nested-jobs-").FullName;
            using var signal = new ExecJobWakeSignal();
            using var broadcast = new AssistantDeltaBroadcaster();
            using var cancellation = new ExecJobCancellationCoordinator();
            try
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = f.ConnectionString
                }).Build();
                var store = new ExecJobStore(configuration, TestWorkspaces.Create(root).AgentRoots(), signal, broadcast, cancellation);
                var leadJob = await EnqueueJob(f, store, leadClaim);
                var leafJob = await EnqueueJob(f, store, leafClaim);
                Assert.Equal(started.ConversationId, await store.ResolveAccessibleConversationAsync(leadClaim, leafJob, f.Token));
                Assert.Equal(lead.Conversation, await store.ResolveAccessibleConversationAsync(leadClaim, leadJob, f.Token));
                Assert.Null(await store.ResolveAccessibleConversationAsync(leafClaim, leadJob, f.Token));
                // The root's scope is its own members, not theirs.
                Assert.Equal(lead.Conversation, await store.ResolveAccessibleConversationAsync(f.Parent, leadJob, f.Token));
                Assert.Null(await store.ResolveAccessibleConversationAsync(f.Parent, leafJob, f.Token));
                using var listed = JsonDocument.Parse(JsonSerializer.Serialize(await store.ListProviderPayloadAsync(
                    leadClaim.OwnerUserId, leadClaim.ConversationId, new(20, null, null, null, false), f.Token, leadClaim)));
                Assert.Equal(new[] { leadJob, leafJob }.Order(),
                    listed.RootElement.GetProperty("jobs").EnumerateArray().Select(job => job.GetProperty("job_id").GetGuid()).Order());
            }
            finally { Directory.Delete(root, recursive: true); }
        });
    }

    [PostgreSqlFact]
    public async Task StatusAcknowledgmentRetainsDetachedJobHandoffMetadata()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var childClaim = f.Parent with { Id = child.Id, ConversationId = child.Conversation, ParentConversationId = f.Parent.ConversationId };
            var tool = await f.Tool(childClaim);
            var job = Guid.NewGuid();
            await f.Execute("""
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,
                    tool_execution_id,command,timeout_policy,timeout_seconds,steer_on_complete,status)
                    VALUES(@job,@owner,@agent,@child_conversation,@child,@tool,'printf evidence','override',60,true,'queued');
                """, ("job", job), ("child_conversation", child.Conversation), ("child", child.Id), ("tool", tool));
            await f.Finish(child, "succeeded", "Launched the requested detached verification process.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            var report = Assert.Single((await f.Status()).EnumerateArray()).GetProperty("report").GetString();
            Assert.Contains("Launched the requested detached verification process.", report);
            Assert.Contains(job.ToString(), report);
            Assert.Contains("exec_status/exec_cancel", report);
            Assert.Contains("exec_history", report);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE kind='subagent' AND owner_user_id=@owner AND delivered_at IS NOT NULL AND delivery_kind='observed'"));
            Assert.False(Assert.Single((await f.Status()).EnumerateArray()).TryGetProperty("report", out _));
            Assert.Contains(job.ToString(), Assert.Single((await f.Status(child.Handle)).EnumerateArray()).GetProperty("report").GetString());
        });
    }

    private static async Task<Guid> EnqueueJob(Fixture fixture, ExecJobStore store, RunWorker.RunClaim claim)
    {
        var tool = await fixture.Tool(claim);
        await using var connection = await fixture.Open();
        await using var transaction = await connection.BeginTransactionAsync(fixture.Token);
        var job = await store.EnqueueAsync(claim, claim.AgentId, tool, "printf evidence", "override", 60, true,
            connection, transaction, fixture.Token);
        await transaction.CommitAsync(fixture.Token);
        return job;
    }
}
