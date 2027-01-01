using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A member's background jobs: their completion
// notifies the member, running or idle (it wakes it under the slot rules), never its parent; retirement cancels them and
// retires once they have settled; a retired member's undelivered wakes go with it.
public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task AMembersJobCompletionStaysWithTheMemberAndWakesItWhenIdle()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var job = await InsertJobAsync(f, child, "succeeded");
            await f.Complete(child, "Started the build as a background job.");
            await EnqueueJobNoticeAsync(f, child, job, "succeeded", 10);
            await f.Store.ReconcileAsync(f.Token);
            // The notice stays in the member's conversation (the reconcile pass moves nothing to the parent) and wakes it.
            Assert.Equal(child.Conversation, await f.Scalar("SELECT conversation_id FROM conversation_wakes WHERE source_id=@job", ("job", job)));
            Assert.Equal(1L, await f.AutonomousWakes(child.Conversation));
            var resumed = Assert.IsType<Child>(await f.Activate(child.Conversation));
            Assert.Equal(true, await f.Scalar("""
                SELECT wake.delivered_run_id=@resumed AND task.parent_run_id=@run AND task.member_id=(SELECT member_id FROM subagent_tasks WHERE id=@first)
                FROM conversation_wakes wake JOIN subagent_tasks task ON task.id=@resumed WHERE wake.source_id=@job;
                """, ("job", job), ("resumed", resumed.Id), ("first", child.Id)));
            Assert.Contains($"Job ID: {job:D}", (string)(await f.Scalar(
                "SELECT content FROM messages WHERE run_id=@resumed AND role='user'", ("resumed", resumed.Id)))!, StringComparison.Ordinal);
        });
    }

    // The wake waits for a free slot like a message would, and the member does not retire while it waits.
    [PostgreSqlFact]
    public async Task AnIdleMembersJobNoticeWaitsForASlotAndHoldsItsRetirement()
    {
        await WithStore(async f =>
        {
            await f.Execute("UPDATE subagent_settings SET active_children_per_agent=1");
            try
            {
                var child = await f.Create();
                var job = await InsertJobAsync(f, child, "succeeded");
                await f.Complete(child, "Started a job.");
                var busy = await f.Create("Other work");
                await EnqueueJobNoticeAsync(f, child, job, "succeeded", 10);
                Assert.Equal(0L, await f.AutonomousWakes(child.Conversation));
                Assert.Null(await f.Activate(child.Conversation));
                await Age(f, child, hours: 2);
                await f.Store.ReconcileAsync(f.Token);
                Assert.Equal("finished", await f.State(child.Handle));
                await f.Complete(busy, "Done.");
                Assert.Equal(1L, await f.AutonomousWakes(child.Conversation));
                Assert.NotNull(await f.Activate(child.Conversation));
            }
            finally { await f.Execute("UPDATE subagent_settings SET active_children_per_agent=0"); }
        });
    }

    // A job that drains after its notice was enqueued (cancellation, then the process's final byte counts) updates the
    // notice in place while it is unreserved; a notice reserved for steering keeps what the running member was offered.
    [PostgreSqlFact]
    public async Task ALateJobDrainUpdatesOnlyAnUnreservedNotice()
    {
        foreach (var reserved in new[] { false, true })
            await WithStore(async f =>
            {
                var child = await f.Create();
                var job = await InsertJobAsync(f, child, "cancelled");
                await f.Running(child);
                var wakes = await EnqueueJobNoticeAsync(f, child, job, "cancelled", 0);
                var wake = (Guid)(await f.Scalar("SELECT id FROM conversation_wakes WHERE source_id=@job", ("job", job)))!;
                if (reserved) Assert.NotNull(await wakes.ReserveSteeringAsync(f.Parent.OwnerUserId, wake, child.Id, f.Token));
                await f.Complete(child, "Done.");
                await EnqueueJobNoticeAsync(f, child, job, "cancelled", 99);
                Assert.Equal(child.Conversation, await f.Scalar("SELECT conversation_id FROM conversation_wakes WHERE id=@wake", ("wake", wake)));
                Assert.Contains(reserved ? "stdout 0 bytes" : "stdout 99 bytes",
                    (string)(await f.Scalar("SELECT content FROM conversation_wakes WHERE id=@wake", ("wake", wake)))!, StringComparison.Ordinal);
                Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE source_id=@job", ("job", job)));
            });
    }

    // Inactivity retirement cancels the member's jobs through the job store, holds the member (and its held messages) until
    // they have settled, keeps their cancellation notices from waking it, and then deletes every undelivered wake with it.
    [PostgreSqlFact]
    public async Task InactivityRetirementCancelsTheMembersJobsAndRetiresOnceTheySettle()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            var running = await InsertJobAsync(f, child, "running", timeoutSeconds: -1);
            var queued = await InsertJobAsync(f, child, "queued");
            await f.NextParentRun();
            await f.Send(f.Parent, child.Handle, "For your next activation.", wake: false);
            await Age(f, child, hours: 2);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("finished", await f.State(child.Handle)); // Retiring: its service job is still settling.
            Assert.Equal(true, await f.Scalar("SELECT retire_deferred_at IS NOT NULL AND retire_requested_at IS NULL FROM team_members WHERE conversation_id=@c",
                ("c", child.Conversation)));
            Assert.Equal("cancelled,cancelled", await f.Scalar("SELECT string_agg(status,',') FROM exec_jobs WHERE id=ANY(@jobs)",
                ("jobs", new[] { running, queued })));
            Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE kind='exec_job' AND conversation_id=@c",
                ("c", child.Conversation)));
            Assert.Equal(0L, await f.AutonomousWakes(child.Conversation)); // Its retirement's cancellations wake nobody.
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(1L, await f.Scalar( // The held message stays while the member does.
                "SELECT count(*) FROM conversation_wakes WHERE kind='agent_message' AND conversation_id=@c AND delivered_at IS NULL",
                ("c", child.Conversation)));
            await f.Execute("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE id=@job", ("job", running));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("retired", await f.State(child.Handle));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@c AND delivered_at IS NULL",
                ("c", child.Conversation)));
        });
    }

    // subagent retire cancels the jobs once its decision commits, and says the member retires when they are cancelled.
    [PostgreSqlFact]
    public async Task RetireCancelsTheMembersJobs()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            var job = await InsertJobAsync(f, child, "running");
            await f.NextParentRun();
            Assert.Contains("retiring once its background jobs are cancelled",
                await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token), StringComparison.Ordinal);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", job)));
            await f.Execute("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE id=@job", ("job", job));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("retired", await f.State(child.Handle));
        });
    }

    // The sweep's mark of an inactivity retirement waiting for cancelled jobs ends when the member is resumed: its next jobs
    // are neither cancelled for that old retirement nor kept from waking it. The parent's own retire request stands.
    [PostgreSqlFact]
    public async Task AResumedMemberLeavesItsInactivityRetirementButNotARetireRequest()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var old = await InsertJobAsync(f, child, "running");
            await f.Complete(child, "Started a build.");
            await Age(f, child, hours: 2);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", old)));
            Assert.Equal(true, await f.Scalar("SELECT retire_deferred_at IS NOT NULL AND retire_requested_at IS NULL FROM team_members WHERE conversation_id=@c",
                ("c", child.Conversation)));
            await f.NextParentRun();
            await f.Send(f.Parent, child.Handle, "Build the docs too.");
            var resumed = Assert.IsType<Child>(await f.Activate(child.Conversation));
            Assert.Equal(true, await f.Scalar("SELECT retire_deferred_at IS NULL FROM team_members WHERE conversation_id=@c", ("c", child.Conversation)));
            var build = await InsertJobAsync(f, resumed, "running");
            await f.Complete(resumed, "Started the docs build.");
            await f.Execute("UPDATE exec_jobs SET process_settled_at=clock_timestamp() WHERE id=@job", ("job", old));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("finished", await f.State(child.Handle));
            Assert.Equal("running", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", build)));
            await EnqueueJobNoticeAsync(f, child, old, "cancelled", 0); // Its retirement's cancellation notice now reaches it.
            Assert.Equal(1L, await f.Scalar($"""
                SELECT count(*) FROM conversation_wakes wake WHERE wake.source_id=@job AND {ConversationWakeStore.AutonomousWakeSql}
                """, ("job", old)));

            // The parent's retire request survives a resumption.
            await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", build)));
            await f.Send(f.Parent, child.Handle, "One more thing.");
            Assert.NotNull(await f.Activate(child.Conversation));
            Assert.Equal(true, await f.Scalar("SELECT retire_requested_at IS NOT NULL FROM team_members WHERE conversation_id=@c", ("c", child.Conversation)));
        });
    }

    // A job that cannot be cancelled does not fail the committed retire: the call answers, and the sweep retries.
    [PostgreSqlFact]
    public async Task AFailedCancellationIsRetriedByTheSweepWithoutFailingTheRetire()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var job = await InsertJobAsync(f, child, "running");
            await f.Complete(child, "Started a build.");
            var trigger = "refuse_" + job.ToString("N");
            await f.Execute($"""
                CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $body$ BEGIN RAISE EXCEPTION 'refused for the test'; END $body$;
                CREATE TRIGGER {trigger} BEFORE UPDATE ON exec_jobs FOR EACH ROW WHEN (OLD.id='{job}') EXECUTE FUNCTION {trigger}();
                """);
            try
            {
                await f.NextParentRun();
                Assert.Contains("retiring once its background jobs are cancelled",
                    await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token), StringComparison.Ordinal);
                Assert.Equal("running", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", job)));
                await f.Store.ReconcileAsync(f.Token);
                Assert.Equal("running", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", job)));
            }
            finally { await f.Execute($"DROP TRIGGER {trigger} ON exec_jobs; DROP FUNCTION {trigger}();"); }
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", job)));
        });
    }

    // A passive Harness notice (say, an isolated child's parked branch) to a member that retires is deleted with it, not left
    // as an orphaned wake.
    [PostgreSqlFact]
    public async Task ARetiringMembersPassiveNoticeGoesWithIt()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Complete(child, "Done.");
            var notice = Guid.NewGuid();
            await f.Execute("""
                INSERT INTO team_notices(id,owner_user_id,conversation_id,authority_run_id,wake) VALUES(@notice,@owner,@c,@child,FALSE);
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at)
                    SELECT gen_random_uuid(),@owner,@c,execution_scope_id,'team_notice',@notice,'[Harness worktree notice] parked.',clock_timestamp()
                    FROM runs WHERE id=@child;
                """, ("notice", notice), ("c", child.Conversation), ("child", child.Id));
            await f.NextParentRun();
            Assert.Contains("retired", await f.Store.RetireAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token), StringComparison.Ordinal);
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE source_id=@notice", ("notice", notice)));
        });
    }

    // status team_tokens is the whole team below the caller: the root counts its nested members (finding 8).
    [PostgreSqlFact]
    public async Task TeamTokensCountTheWholeSubtree()
    {
        await WithSettings("max_depth=2", async f =>
        {
            var (lead, leaf) = await TwoLevels(f);
            await f.Execute("UPDATE runs SET prompt_tokens=1000,completion_tokens=100,total_tokens=1100 WHERE id=@lead;"
                + " UPDATE runs SET prompt_tokens=20000,completion_tokens=2000,total_tokens=22000 WHERE id=@leaf",
                ("lead", lead.Id), ("leaf", leaf.Id));
            await f.NextParentRun();
            using var status = System.Text.Json.JsonDocument.Parse(await f.Store.StatusAsync(f.Parent, await f.Tool(f.Parent), null, f.Token));
            Assert.Equal("21k in/2.1k out", status.RootElement.GetProperty("team_tokens").GetString());
        });
    }

    // A command its run waited for until it moved to the background (ForegroundCommands) is still part of its task. The member
    // reports once, when it has the result, so its parent pays for one turn and not for one that says the build still runs.
    // The same holds for one that its run yielded to, also while it waits for a slot.
    [PostgreSqlTheory]
    [InlineData("running")]
    [InlineData("queued")]
    [InlineData("succeeded")]
    public async Task AMemberWaitsForItsMovedCommandAndReportsOnce(string status)
    {
        var endedBeforeItsRun = status == "succeeded";
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            var job = await InsertJobAsync(f, child, status, moved: true);
            if (endedBeforeItsRun) await EnqueueJobNoticeAsync(f, child, job, "succeeded", 10);
            await f.Complete(child, "The build runs in the background.");
            Assert.Equal(0L, await f.WakeCount(child.Id));
            Assert.Equal(("waiting", "command"), await ListedStateAsync(f, child));
            if (!endedBeforeItsRun)
            {
                Assert.Equal(0L, await f.AutonomousWakes(child.Conversation));
                await f.Execute("UPDATE exec_jobs SET status='succeeded',exit_code=0,started_at=COALESCE(started_at,clock_timestamp()),completed_at=clock_timestamp() WHERE id=@job", ("job", job));
                await EnqueueJobNoticeAsync(f, child, job, "succeeded", 10);
            }
            var resumed = Assert.IsType<Child>(await f.Activate(child.Conversation));
            Assert.Equal("queued", (await ListedStateAsync(f, child)).Status);
            await f.Complete(resumed, "The build passed.");
            Assert.Equal((0L, 1L), (await f.WakeCount(child.Id), await f.WakeCount(resumed.Id)));
            Assert.Equal(("finished", null), await ListedStateAsync(f, child));
        });
    }

    // A background job that the member started itself is no part of its answer: it reports at once, as before.
    [PostgreSqlFact]
    public async Task AMemberDoesNotWaitForABackgroundJobItStarted()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            await InsertJobAsync(f, child, "running");
            await f.Complete(child, "Started the server.");
            Assert.Equal(1L, await f.WakeCount(child.Id));
            Assert.Equal("finished", await f.State(child.Handle));
        });
    }

    // Its parent wants no answer any more: the command ends, and the notice of its end starts nothing.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingAMemberEndsItsMovedCommandToo(bool running)
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            var moved = await InsertJobAsync(f, child, "running", moved: true);
            var service = await InsertJobAsync(f, child, "running", timeoutSeconds: -1);
            if (!running) await f.Complete(child, "The build runs in the background.");
            await f.Store.CancelAsync(f.Parent, await f.Tool(f.Parent), [child.Handle], f.Token);
            Assert.Equal(("cancelled", "running"), ((string?)await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", moved)),
                (string?)await f.Scalar("SELECT status FROM exec_jobs WHERE id=@job", ("job", service))));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM conversation_wakes WHERE source_id=@job", ("job", moved)));
            Assert.Equal(0L, await f.AutonomousWakes(child.Conversation));
            if (running) await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(running ? "cancelled" : "finished", await f.State(child.Handle));
            Assert.Equal(0L, await f.WakeCount(child.Id));
        });
    }

    // Once the main conversation's work was revoked (a rewind, say) the result wakes nobody, so the member does not wait for it for ever.
    [PostgreSqlFact]
    public async Task RevokingTheMainConversationsWorkEndsTheWaitForAMovedCommand()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            await f.Running(child);
            await InsertJobAsync(f, child, "running", moved: true);
            await f.Complete(child, "The build runs in the background.");
            await f.Execute("UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run)");
            Assert.Equal(("waiting", "command"), await ListedStateAsync(f, child));
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(("finished", null), await ListedStateAsync(f, child));
        });
    }

    private static async Task<(string Status, string? WaitingFor)> ListedStateAsync(Fixture f, Child child)
    {
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        var listed = (await SubagentStore.ReadListAsync(connection, transaction, f.Parent.OwnerUserId, f.Parent.ConversationId, f.Token))!
            .Items.Single(item => item.ConversationId == child.Conversation);
        return (listed.Status, listed.WaitingFor);
    }

    private static async Task<Guid> InsertJobAsync(Fixture f, Child child, string status, int timeoutSeconds = 60, bool moved = false)
    {
        var job = Guid.NewGuid();
        await f.Execute("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,command,status,exit_code,requested_at,started_at,completed_at)
            VALUES(@job,@owner,@agent,@child_conversation,@child,100+(SELECT count(*) FROM tool_executions WHERE run_id=@child),
                100+(SELECT count(*) FROM tool_executions WHERE run_id=@child),
                @job::text,'command','succeeded',0,clock_timestamp(),clock_timestamp(),clock_timestamp());
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,
                command,timeout_policy,timeout_seconds,steer_on_complete,moved,status,exit_code,started_at,completed_at,process_settled_at)
            VALUES(@job,@owner,@agent,@child_conversation,@child,@job,'make build',CASE WHEN @timeout=-1 THEN 'unlimited' ELSE 'override' END,
                @timeout,true,@moved,@status,CASE WHEN @status='succeeded' THEN 0 END,
                CASE WHEN @status<>'queued' THEN clock_timestamp() END,
                CASE WHEN @status NOT IN ('queued','running') THEN clock_timestamp() END,
                CASE WHEN @status NOT IN ('queued','running') THEN clock_timestamp() END);
            """, ("child", child.Id), ("child_conversation", child.Conversation), ("job", job), ("status", status), ("timeout", timeoutSeconds),
            ("moved", moved));
        return job;
    }

    private static async Task<ConversationWakeStore> EnqueueJobNoticeAsync(Fixture f, Child child, Guid job, string status, long stdout)
    {
        using var signal = new ConversationWakeSignal();
        var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"), signal);
        await using var connection = await f.Open();
        await using var transaction = await connection.BeginTransactionAsync(f.Token);
        await wakes.EnqueueExecCompletionAsync(connection, transaction, job, f.Parent.OwnerUserId, child.Conversation, "make build", status,
            DateTime.UtcNow.AddMinutes(-1), status == "succeeded" ? 0 : null, status == "succeeded" ? null : "Cancellation requested",
            stdout, 0, f.Token);
        await transaction.CommitAsync(f.Token);
        return wakes;
    }

    // The member's last activity (its creation and its activations) moved into the past, past the retirement setting.
    private static async Task Age(Fixture f, Child child, int hours) => await f.Execute("""
        UPDATE subagent_tasks SET created_at=created_at-make_interval(hours=>@hours),reported_at=reported_at-make_interval(hours=>@hours)
            WHERE child_conversation_id=@c;
        UPDATE runs SET completed_at=completed_at-make_interval(hours=>@hours) WHERE conversation_id=@c;
        UPDATE team_members SET created_at=created_at-make_interval(hours=>@hours) WHERE conversation_id=@c;
        """, ("c", child.Conversation), ("hours", hours));
}
