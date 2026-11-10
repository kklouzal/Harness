using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Release 1 of subagent teams (review/subagents/plan.md section 11): activations, resume, messages, waits and retirement.
public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task AFinishedMemberResumesInItsOwnConversationAndReportsAgain()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "First pass: found two parser defects.");
            Assert.Equal("finished", await f.State(child.Handle));
            Assert.Null(await f.Activate(child.Conversation)); // Nothing wakes a finished member by itself.
            await f.NextParentRun();
            using (var sent = JsonDocument.Parse(await f.Send(f.Parent, child.Handle, "Fix the second defect too.")))
                Assert.Equal(child.Handle, Assert.Single(sent.RootElement.GetProperty("sent").EnumerateArray()).GetString());
            Assert.Equal("queued", await f.State(child.Handle));
            var resumed = (await f.Activate(child.Conversation))!;
            Assert.NotEqual(child.Id, resumed.Id);
            Assert.Equal("[Harness agent message] From: parent\nFix the second defect too.",
                await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", resumed.Id)));
            // The resumed activation answers to the run that sent the message.
            Assert.Equal(f.Parent.Id, await f.Scalar("SELECT parent_run_id FROM subagent_tasks WHERE id=@r", ("r", resumed.Id)));
            await f.Complete(resumed, "Second pass: both defects fixed; tests pass.");
            Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE member_id=(SELECT member_id FROM subagent_tasks WHERE id=@r)",
                ("r", resumed.Id)));
            Assert.Contains("Second pass", (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r",
                ("r", resumed.Id)))!);
        });
    }

    [PostgreSqlFact]
    public async Task ABroadcastReachesActiveChildrenOnlyAndAHeldMessageWakesNobody()
    {
        await WithStore(async f =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Send(f.Parent, "children", "Anyone?"));
            var finished = await f.Create("Finished part");
            await f.Complete(finished, "Done.");
            var running = await f.Create("Running part");
            await f.Running(running);
            using (var sent = JsonDocument.Parse(await f.Send(f.Parent, "children", "Use the new API.")))
                Assert.Equal(running.Handle, Assert.Single(sent.RootElement.GetProperty("sent").EnumerateArray()).GetString());
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@c AND kind='agent_message' AND delivered_at IS NULL",
                ("c", finished.Conversation)));
            // An FYI to an idle member waits for its next run instead of waking it.
            using (var held = JsonDocument.Parse(await f.Send(f.Parent, finished.Handle, "FYI: the API changed.", wake: false)))
                Assert.Equal(finished.Handle, Assert.Single(held.RootElement.GetProperty("held").EnumerateArray()).GetString());
            Assert.Equal(0L, await f.AutonomousWakes(finished.Conversation));
            // A message the running member had not received when it finished resumes it: nothing addressed is lost.
            await f.Complete(running, "Adapted.");
            Assert.Equal("queued", await f.State(running.Handle));
        });
    }

    [PostgreSqlFact]
    public async Task AChildQuestionReachesTheParentAndTheReplyWakesTheChild()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var member = await f.Running(child);
            using (var self = JsonDocument.Parse(await f.Send(member, "boundary-audit-1", "Talking to myself.")))
                Assert.Equal("yourself", self.RootElement.GetProperty("not_sent").GetProperty("boundary-audit-1").GetString());
            await f.Send(member, "parent", "Should I also cover the legacy parser?");
            Assert.Equal("[Harness agent message] From: boundary-audit-1 (your child)\nShould I also cover the legacy parser?",
                await f.Scalar("SELECT content FROM conversation_wakes WHERE conversation_id=@conversation AND kind='agent_message'"));
            using (var waiting = JsonDocument.Parse(await f.Wait(member)))
                Assert.Equal(SubagentSettings.Defaults.WaitTimeoutMinutes, waiting.RootElement.GetProperty("timeout_min").GetInt32());
            await f.Complete(child, "Waiting for the parent's answer.");
            // Ending with a wait reports nothing: the parent already has the question.
            Assert.Equal(0L, await f.WakeCount(child.Id));
            Assert.Equal("waiting", await f.State(child.Handle));
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId)); // The question wakes an idle parent.
            await f.NextParentRun();
            await f.Execute("UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='turn',delivered_run_id=@run WHERE conversation_id=@conversation");
            await f.Send(f.Parent, child.Handle, "Yes, cover it.");
            var timer = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE conversation_id=@c AND kind='team_wait'", ("c", child.Conversation)))!;
            var answered = (await f.Activate(child.Conversation))!;
            Assert.Contains("Yes, cover it.", (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'", ("r", answered.Id)))!);
            // The reply superseded the wait: its timeout can never cause a second wake.
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_waits WHERE conversation_id=@c", ("c", child.Conversation)));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE id=@t", ("t", timer)));
            Assert.Equal("queued", await f.State(child.Handle)); // Its activation waits for a worker.
        });
    }

    [PostgreSqlFact]
    public async Task WaitForAllHoldsReportsUntilTheLastChildAndDeliversThemTogether()
    {
        await WithStore(async f =>
        {
            var first = await f.Create("First part");
            var second = await f.Create("Second part");
            await f.Wait(f.Parent, all: true);
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            await f.Complete(first, "First done.");
            Assert.Equal(1L, await f.WakeCount(first.Id));
            Assert.Equal(0L, await f.AutonomousWakes(f.Parent.ConversationId));
            await f.Complete(second, "Second done.");
            Assert.Equal(2L, await f.AutonomousWakes(f.Parent.ConversationId));
            using var signal = new ConversationWakeSignal();
            var queued = await new ConversationWakeStore(f.Configuration, signal).TryQueueDueRunAsync(f.Parent.OwnerUserId,
                f.Parent.ConversationId, f.Parent.ProviderType, null, DateTime.UtcNow.AddSeconds(1), f.Token);
            Assert.NotNull(queued);
            Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE delivered_run_id=@r", ("r", queued!.RunId)));
        });
    }

    [PostgreSqlFact]
    public async Task WaitForAnyWakesOnTheFirstReport()
    {
        await WithStore(async f =>
        {
            var first = await f.Create("First part");
            await f.Create("Second part");
            await f.Wait(f.Parent);
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            await f.Complete(first, "First done.");
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
        });
    }

    [PostgreSqlFact]
    public async Task AWaitTimeoutWakesOnceAndIsCancelledWhenSomethingElseWakesFirst()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Wait(f.Parent, all: true, timeout: 5);
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@conversation AND kind='team_wait'"));
            // The timeout falls due: it wakes the parent although the child is still running.
            await f.Execute("UPDATE conversation_wakes SET wake_at=clock_timestamp()-interval '1 second' WHERE kind='team_wait'");
            Assert.Equal(1L, await f.AutonomousWakes(f.Parent.ConversationId));
            await f.Execute("UPDATE conversation_wakes SET wake_at=clock_timestamp()+interval '5 minutes' WHERE kind='team_wait'");
            // The report wins instead: once the parent's next run starts, the pending timeout is gone.
            await f.Complete(child, "Done early.");
            using var signal = new ConversationWakeSignal();
            Assert.NotNull(await new ConversationWakeStore(f.Configuration, signal).TryQueueDueRunAsync(f.Parent.OwnerUserId,
                f.Parent.ConversationId, f.Parent.ProviderType, null, DateTime.UtcNow.AddSeconds(1), f.Token));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@conversation AND kind='team_wait'"));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM team_waits WHERE conversation_id=@conversation"));
        });
    }

    [PostgreSqlFact]
    public async Task WaitIsRefusedWithNothingOutstandingAndNamesChildrenWaitingForAReply()
    {
        await WithStore(async f =>
        {
            var nothing = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Wait(f.Parent));
            Assert.Contains("Nothing to wait for", nothing.Message, StringComparison.Ordinal);
            var child = await f.Create();
            var member = await f.Running(child);
            await f.Send(member, "parent", "Which branch?");
            await f.Wait(member);
            await f.Complete(child, "Asked.");
            await f.Execute("UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='observed',delivered_run_id=@run WHERE conversation_id=@conversation");
            var reply = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Wait(f.Parent));
            Assert.Contains(child.Handle, reply.Message, StringComparison.Ordinal);
        });
    }

    [PostgreSqlFact]
    public async Task RetirementEndsTheMemberButKeepsItsTranscript()
    {
        await WithStore(async f =>
        {
            var running = await f.Create("Still running");
            using (var refused = JsonDocument.Parse(await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [running.Handle], f.Token)))
                Assert.StartsWith("running", refused.RootElement.GetProperty(running.Handle).GetString());
            var child = await f.Create();
            await f.Complete(child, "Done.");
            await f.Send(f.Parent, child.Handle, "FYI only.", wake: false);
            using (var retired = JsonDocument.Parse(await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token)))
                Assert.Equal("retired", retired.RootElement.GetProperty(child.Handle).GetString());
            Assert.Equal("retired", await f.State(child.Handle));
            Assert.DoesNotContain((await f.Status()).EnumerateArray(), item => item.GetProperty("handle").GetString() == child.Handle);
            // Gone: its pending messages and every way to start it again. Kept: its conversation, runs and messages.
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@c AND delivered_at IS NULL", ("c", child.Conversation)));
            Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM messages WHERE conversation_id=@c", ("c", child.Conversation)));
            using (var sent = JsonDocument.Parse(await f.Send(f.Parent, child.Handle, "Come back.")))
                Assert.Equal("retired", sent.RootElement.GetProperty("not_sent").GetProperty(child.Handle).GetString());
            Assert.Null(await f.Activate(child.Conversation));
            using var connection = await f.Open();
            Assert.Null(await SubagentStore.ReadListAsync(connection, await connection.BeginTransactionAsync(f.Token), f.Parent.OwnerUserId,
                Guid.NewGuid(), f.Token));
            // Its handle is never reused.
            var next = await f.Create();
            Assert.NotEqual(child.Handle, next.Handle);
        });
    }

    [PostgreSqlFact]
    public async Task InactivityRetiresFinishedMembersAndWaitsForTheirBackgroundJobs()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            Assert.True(await f.Store.ReconcileAsync(f.Token) is { } delay && delay > TimeSpan.FromMinutes(50));
            var job = Guid.NewGuid();
            var tool = await f.Tool(await f.Running(new(child.Id, child.Conversation)), "exec");
            await f.Execute("""
                UPDATE runs SET status='succeeded' WHERE id=@child;
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,timeout_policy,timeout_seconds,status)
                    VALUES(@job,@owner,@agent,@child_conversation,@child,@tool,'sleep 600','override',60,'queued');
                UPDATE subagent_tasks SET created_at=created_at-interval '2 hours',reported_at=reported_at-interval '2 hours' WHERE id=@child;
                UPDATE runs SET completed_at=completed_at-interval '2 hours' WHERE id=@child;
                UPDATE team_members SET created_at=created_at-interval '2 hours' WHERE conversation_id=@child_conversation;
                """, ("job", job), ("child", child.Id), ("child_conversation", child.Conversation), ("tool", tool));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("finished", await f.State(child.Handle)); // Deferred while its job runs.
            await f.Execute("UPDATE exec_jobs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@job", ("job", job));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("retired", await f.State(child.Handle));
        });
    }

    // A send and a retirement of the same member serialize on its row: the send either lands before the member retires
    // (and then defers nothing, as its wake is deleted with it) or sees it retired.
    [PostgreSqlFact]
    public async Task ASendRacingARetirementSeesTheMemberRetired()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            await using var retiring = await f.Open();
            await using var transaction = await retiring.BeginTransactionAsync(f.Token);
            await using (var retire = new NpgsqlCommand(
                "UPDATE team_members SET retired_at=clock_timestamp() WHERE conversation_id=@c", retiring, transaction))
            {
                retire.Parameters.AddWithValue("c", child.Conversation);
                await retire.ExecuteNonQueryAsync(f.Token);
            }
            var send = f.Send(f.Parent, child.Handle, "Resume, please.");
            await Task.Delay(300, f.Token);
            Assert.False(send.IsCompleted);
            await transaction.CommitAsync(f.Token);
            using var sent = JsonDocument.Parse(await send);
            Assert.Equal("retired", sent.RootElement.GetProperty("not_sent").GetProperty(child.Handle).GetString());
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@c AND delivered_at IS NULL", ("c", child.Conversation)));
        });
    }

    [PostgreSqlFact]
    public async Task UsageIsAccountedPerMemberAcrossActivations()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Execute("UPDATE runs SET prompt_tokens=12000,completion_tokens=800,total_tokens=12800 WHERE id=@c", ("c", child.Id));
            await f.Complete(child, "Done.");
            await f.NextParentRun();
            await f.Send(f.Parent, child.Handle, "Again.");
            var again = (await f.Activate(child.Conversation))!;
            await f.Execute("UPDATE runs SET prompt_tokens=3000,completion_tokens=200,total_tokens=3200 WHERE id=@c", ("c", again.Id));
            Assert.Equal("15k in/1k out", Assert.Single((await f.Status(child.Handle)).EnumerateArray()).GetProperty("tokens").GetString());
            using (var team = JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), null, f.Token)))
                Assert.Equal("15k in/1k out", team.RootElement.GetProperty("team_tokens").GetString());
            await using var connection = await f.Open();
            await using var transaction = await connection.BeginTransactionAsync(f.Token);
            var item = Assert.Single(Assert.IsType<SubagentStore.SubagentList>(await SubagentStore.ReadListAsync(connection, transaction,
                f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token)).Items);
            Assert.Equal((15_000L, 1_000L), (item.PromptTokens, item.CompletionTokens));
            Assert.Equal(child.Handle, item.Handle);
        });
    }
}

public sealed partial class SubagentStoreTests
{
    // A restart fails the runs that lost their executor; every team state is durable: the interrupted activation is
    // settled and reported, a waiting member keeps its wait and its timeout still wakes it.
    [PostgreSqlFact]
    public async Task ARestartReportsInterruptedActivationsAndKeepsWaits()
    {
        await using var schema = await WorkerWake.Schema.CreateAsync("subagent_restart");
        await WithStore(async f =>
        {
            var running = await f.Create("Interrupted");
            await f.Running(running);
            var waiting = await f.Create("Waiting");
            await f.Wait(await f.Running(waiting), timeout: 5);
            await f.Complete(waiting, "Asked.");
            await RunWorker.FailInterruptedRunsAsync(f.ConnectionString, f.Token);
            await f.Store.RecoverAsync(f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Contains("Status: failed", (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE kind='subagent' AND source_id=@r",
                ("r", running.Id)))!);
            await f.NextParentRun(); // The restart failed the parent's run too; the user's next turn is a new one.
            Assert.Equal("waiting", await f.State(waiting.Handle));
            await f.Execute("UPDATE conversation_wakes SET wake_at=clock_timestamp()-interval '1 second' WHERE kind='team_wait'");
            var resumed = (await f.Activate(waiting.Conversation))!;
            Assert.Contains("Timed out after 5 min", (string)(await f.Scalar("SELECT content FROM messages WHERE run_id=@r AND role='user'",
                ("r", resumed.Id)))!);
        }, schema.ConnectionString);
    }
}
