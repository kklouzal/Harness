using System.Text.Json;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Pause and resume, calendar schedules, and delivery of a scheduled job's results to where the job was created
/// (docs/execution.md#cron-and-isolated-occurrences): a web conversation gets a Harness notice without a provider call, a
/// channel gets one outbox message with its binding's lineage, and every ended run records one decision.
/// </summary>
public sealed class CronDeliveryPostgreSqlTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private sealed record Fixture(string Cs, Microsoft.Extensions.Configuration.IConfiguration Configuration, Guid Owner, Guid Agent, ProviderConfig Provider,
        CronJobStore Store, CronDelivery Delivery)
    {
        internal CronJobInput Input(string prompt, bool oneShot = false, Guid? originRun = null, bool? deliver = null) =>
            new(prompt, 3_600, 60, false, oneShot, Provider, Provider.Model, null, OriginRunId: originRun, DeliverToOrigin: deliver);

        /// <summary>A web conversation and a finished turn in it (the run whose cron_edit call creates a job).</summary>
        internal async Task<(Guid Conversation, Guid Run)> ConversationAsync(Guid? channelEvent = null)
        {
            var (conversation, run) = (Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(Cs, """
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Planning');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at,channel_origin_event_id)
                    VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp(),@event);
                """, ("conversation", conversation), ("owner", Owner), ("agent", Agent), ("run", run), ("event", (object?)channelEvent ?? DBNull.Value));
            return (conversation, run);
        }

        /// <summary>Admits one occurrence of the job and ends it with this status, reply and error.</summary>
        internal async Task<Guid> RunAsync(Guid job, string status, string? reply, string? error = null, string? tool = null)
        {
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(CronMutationStatus.Succeeded, await Store.RunNowAsync(Owner, job, DateTime.UtcNow, token));
            var run = (await Store.ProcessOneAsync(Owner, DateTime.UtcNow, token)).QueuedRunId!.Value;
            await ExecuteAsync(Cs, """
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,id,1,'assistant',@reply::text FROM runs WHERE id=@run AND @reply::text IS NOT NULL;
                UPDATE runs SET status=@status, error=@error::text, started_at=created_at, completed_at=clock_timestamp() WHERE id=@run;
                """, ("run", run), ("reply", (object?)reply ?? DBNull.Value), ("status", status), ("error", (object?)error ?? DBNull.Value));
            if (tool is not null)
                await ExecuteAsync(Cs, """
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,
                        provider_turn_id,provider_tool_name,provider_arguments_json,command,status,stdout,stderr,exit_code,requested_at,started_at,completed_at)
                    SELECT gen_random_uuid(),r.owner_user_id,@agent,r.conversation_id,r.id,
                        (SELECT COALESCE(max(sequence),0)+1 FROM tool_executions t WHERE t.conversation_id=r.conversation_id),2,
                        'call-' || r.id::text,gen_random_uuid(),@tool,'{}',@tool,'succeeded','{}','',0,clock_timestamp(),clock_timestamp(),clock_timestamp() FROM runs r WHERE r.id=@run;
                    """, ("run", run), ("tool", tool), ("agent", Agent));
            return run;
        }

        internal async Task<(string? Delivery, string? Detail)> DecisionAsync(Guid run)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT delivery, delivery_detail FROM cron_job_runs WHERE run_id=@run", connection);
            command.Parameters.AddWithValue("run", run);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }

        internal Task<CronDelivery.Outcome> DeliverAsync() => Delivery.DeliverNextAsync(Owner, TestContext.Current.CancellationToken);
    }

    private static async Task<Fixture> CreateAsync(string name)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"cron-delivery-{name}-{Guid.NewGuid():N}", "Cron Delivery");
        var owner = (await TestDatabase.InitializeAsync(configuration)).Id;
        var provider = (await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner, TestContext.Current.CancellationToken))!;
        var agent = Guid.NewGuid();
        await ExecuteAsync(cs, "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Scheduler','Work carefully.')",
            ("agent", agent), ("owner", owner));
        var store = new CronJobStore(configuration,
            new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()),
                new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance), NewYork);
        return new(cs, configuration, owner, agent, provider, store, new CronDelivery(configuration));
    }

    // A job that keeps its replies to itself still tells the agent how its runs went.
    [PostgreSqlFact]
    public async Task CronListShowsTheLastRunsOfOneJobWithTheirReplies()
    {
        var f = await CreateAsync("runs");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var job = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Watch quietly.", deliver: false), DateTime.UtcNow, token)).Job!;
            for (var index = 0; index < CronTools.ListedRuns; index++) await f.RunAsync(job.Id, "succeeded", $"Older {index}. " + new string('o', 1_000));
            await f.RunAsync(job.Id, "succeeded", "Newest. " + new string('n', 1_000));
            await f.RunAsync(job.Id, "failed", null, "Provider unavailable.");

            var runs = (await f.Store.ListRunsAsync(f.Owner, job.Id, token, CronTools.ListedRuns))!;
            var replies = await f.Store.ReadRepliesAsync(f.Owner, [.. runs.Select(run => run.Id)], CronTools.NewestReplyLength + 1, token);
            var page = (await f.Store.ListForToolAsync(f.Owner, f.Agent, new(job.Id, 1, 0), token))!;
            using var list = JsonDocument.Parse(RunWorker.CronListProviderContent(page, new(job.Id, 1, 0), runs, replies));
            var shown = list.RootElement.GetProperty("runs").EnumerateArray().ToArray();
            Assert.Equal(CronTools.ListedRuns, shown.Length);
            Assert.Equal("failed", shown[0].GetProperty("status").GetString());
            Assert.Equal("Provider unavailable.", shown[0].GetProperty("error").GetString());
            Assert.True(shown[0].TryGetProperty("started_at", out _) && shown[0].TryGetProperty("completed_at", out _));
            Assert.False(shown[0].TryGetProperty("reply", out _));
            // The newest reply is there at length, an older one as a glimpse that says so.
            Assert.Equal("Newest. " + new string('n', 1_000), shown[1].GetProperty("reply").GetString());
            Assert.False(shown[1].TryGetProperty("reply_truncated", out _));
            Assert.Equal(CronTools.OlderReplyLength, shown[2].GetProperty("reply").GetString()!.Length);
            Assert.True(shown[2].GetProperty("reply_truncated").GetBoolean());

            // A conversation that may not look up memory learns how the runs went, not what they said.
            using var withheld = JsonDocument.Parse(RunWorker.CronListProviderContent(page, new(job.Id, 1, 0), runs, null));
            Assert.All(withheld.RootElement.GetProperty("runs").EnumerateArray(), run => Assert.False(run.TryGetProperty("reply", out _)));
            Assert.Equal(RunWorker.CronRepliesWithheldNote, withheld.RootElement.GetProperty("note").GetString());
            // Another owner's runs have no replies to read.
            Assert.Empty(await f.Store.ReadRepliesAsync(Guid.NewGuid(), [.. runs.Select(run => run.Id)], 10, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner); }
    }

    [PostgreSqlFact]
    public async Task AWebOriginGetsANoticeWithoutAProviderCallOncePerRunAndWaitsWhileItsConversationIsBusy()
    {
        var f = await CreateAsync("web");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, creating) = await f.ConversationAsync();
            var job = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Check   the build\nand report.", originRun: creating), DateTime.UtcNow, token)).Job!;
            Assert.True(job.DeliverToOrigin);
            Assert.Equal(new CronOrigin("conversation", "Planning", true), job.Origin);
            // A job nobody's conversation created (the Cron page, a subagent) has nowhere to deliver.
            var local = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Local."), DateTime.UtcNow, token)).Job!;
            Assert.False(local.DeliverToOrigin);
            Assert.Null(local.Origin);

            Assert.Equal(CronDelivery.Outcome.None, await f.DeliverAsync());
            var run = await f.RunAsync(job.Id, "succeeded", "  The build is green.  ");
            // The run itself was told where its reply goes and how to stay quiet; a job that does not deliver is not.
            Assert.Equal(job.Prompt + CronDelivery.RunNote, await ScalarAsync<string>(f.Cs,
                "SELECT content FROM messages WHERE run_id=@run AND role='user'", ("run", run)));
            Assert.EndsWith("Reply exactly NO_REPLY when there is nothing to report.]", CronDelivery.RunNote, StringComparison.Ordinal);
            // Mid-turn, the origin takes the notice afterwards.
            var busy = Guid.NewGuid();
            await ExecuteAsync(f.Cs, "INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp())",
                ("run", busy), ("owner", f.Owner), ("conversation", conversation));
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            Assert.Null((await f.DecisionAsync(run)).Delivery);
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", busy));
            // Rewound and not yet continued: a notice run now would end the redo, and the next message would hide the notice.
            await ExecuteAsync(f.Cs, """
                INSERT INTO projects(id,owner_user_id,name,default_branch,state,main_commit) VALUES(@project,@owner,'Rewound','main','ready',@sha);
                INSERT INTO project_branches(conversation_id,project_id,owner_user_id,agent_id,branch_name,base_commit,worktree_state)
                    VALUES(@conversation,@project,@owner,@agent,'harness/rewound',@sha,'present');
                INSERT INTO coding_conversations(conversation_id,owner_user_id,project_id) VALUES(@conversation,@owner,@project);
                INSERT INTO coding_checkpoints(id,conversation_id,sequence,kind,run_id,commit_sha,tree_sha) VALUES(@checkpoint,@conversation,1,'turn',@creating,@sha,@sha);
                INSERT INTO coding_rewinds(id,conversation_id,checkpoint_id,scope,origin,target_run_id,safety_ref,safety_commit,previous_tip,restored_paths,state)
                    VALUES(gen_random_uuid(),@conversation,@checkpoint,'files_and_conversation','user',@creating,'refs/harness/safety/a/b',@sha,@sha,1,'pending');
                """, ("project", Guid.NewGuid()), ("owner", f.Owner), ("agent", f.Agent), ("conversation", conversation), ("creating", creating),
                ("checkpoint", Guid.NewGuid()), ("sha", new string('a', 40)));
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            await ExecuteAsync(f.Cs, "UPDATE coding_rewinds SET state='redone', settled_at=clock_timestamp() WHERE conversation_id=@conversation",
                ("conversation", conversation));

            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("delivered", "Shown in the conversation that created this job."), await f.DecisionAsync(run));
            Assert.Equal(CronDelivery.Outcome.None, await f.DeliverAsync());
            var notice = await ScalarAsync<string>(f.Cs, """
                SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id
                WHERE r.conversation_id=@conversation AND r.request_id=@request AND r.status='succeeded' AND m.role='user' AND m.run_sequence=0
                """, ("conversation", conversation), ("request", CronDelivery.NoticeRequestId(run)));
            Assert.StartsWith($"{CronDelivery.NoticeHeader}\nJob ID: {job.Id:D}\nPrompt: Check the build and report.\nRan: ", notice, StringComparison.Ordinal);
            Assert.EndsWith("\n\nThe build is green.", notice, StringComparison.Ordinal);
            // The notice run holds only the notice: no assistant message, no tool call, nothing for a worker to claim.
            Assert.Equal(1L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.request_id=@request",
                ("request", CronDelivery.NoticeRequestId(run))));
            Assert.Equal(0L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running')",
                ("conversation", conversation)));

            // Nothing to report, a question, a self-pause and a cancelled run add nothing; each records why.
            Assert.Equal("The run had nothing to report.", await NothingAsync(await f.RunAsync(job.Id, "succeeded", " NO_REPLY\n")));
            Assert.Equal("The run had nothing to report.", await NothingAsync(await f.RunAsync(job.Id, "succeeded", null)));
            Assert.Equal("The run asked a question; answer it in Run history.", await NothingAsync(await f.RunAsync(job.Id, "succeeded", "Which branch?", tool: "ask_user")));
            Assert.Equal("The run paused itself; the reply of its continuation is delivered.", await NothingAsync(await f.RunAsync(job.Id, "succeeded", "Paused until 5 PM.", tool: "yield_until")));
            Assert.Equal("The run was cancelled.", await NothingAsync(await f.RunAsync(job.Id, "cancelled", "Partial.")));
            var waits = await f.RunAsync(job.Id, "succeeded", "Paused until a command ends.", tool: "exec");
            await ExecuteAsync(f.Cs, """
                INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,command,timeout_policy,timeout_seconds,status,moved,yielded)
                SELECT id,owner_user_id,agent_id,conversation_id,run_id,id,'make','default',60,'queued',true,true FROM tool_executions WHERE run_id=@run
                """, ("run", waits));
            Assert.Equal("The run paused itself; the reply of its continuation is delivered.", await NothingAsync(waits));
            await ExecuteAsync(f.Cs, "DELETE FROM exec_jobs WHERE originating_run_id=@run", ("run", waits));
            // The first failure after a run that did not fail is reported in one line; a repeat is not.
            var failed = await f.RunAsync(job.Id, "failed", null, "Provider unavailable.");
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(failed)).Delivery);
            Assert.EndsWith("\n\nThe scheduled run failed: Provider unavailable.", await ScalarAsync<string>(f.Cs,
                "SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.request_id=@request", ("request", CronDelivery.NoticeRequestId(failed))), StringComparison.Ordinal);
            Assert.Equal("The job failed again; its first failure was reported.", await NothingAsync(await f.RunAsync(job.Id, "failed", null, "Provider unavailable.")));
            Assert.Equal(2L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM runs WHERE conversation_id=@conversation AND request_id LIKE 'wake:cron-result:%'",
                ("conversation", conversation)));

            // Run history's list says what became of each, newest first.
            var runs = (await f.Store.ListRunsAsync(f.Owner, job.Id, token))!;
            Assert.Equal(9, runs.Count);
            Assert.Equal(("failed", "nothing"), (runs[0].Status, runs[0].Delivery));
            Assert.Equal(("succeeded", "delivered"), (runs[^1].Status, runs[^1].Delivery));
            Assert.Null(await f.Store.ListRunsAsync(f.Owner, Guid.NewGuid(), token));

            // Delivery off: runs end undecided; turned on again, they are not made up.
            job = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input(job.Prompt, deliver: false), DateTime.UtcNow, token)).Job!;
            Assert.False(job.DeliverToOrigin);
            var silent = await f.RunAsync(job.Id, "succeeded", "Unseen.");
            Assert.Equal(job.Prompt, await ScalarAsync<string>(f.Cs, "SELECT content FROM messages WHERE run_id=@run AND role='user'", ("run", silent)));
            Assert.Equal(CronDelivery.Outcome.None, await f.DeliverAsync());
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input(job.Prompt, deliver: true), DateTime.UtcNow, token)).Job!;
            Assert.True(job.DeliverToOrigin);
            Assert.Equal(("nothing", "Delivery was off when this run ended."), await f.DecisionAsync(silent));

            // The origin deleted: the job keeps running, and its results stay in Run history.
            await ExecuteAsync(f.Cs, "DELETE FROM conversations WHERE id=@conversation", ("conversation", conversation));
            job = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            Assert.Equal(new CronOrigin("conversation", null, false), job.Origin);
            var orphan = await f.RunAsync(job.Id, "succeeded", "Still green.");
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("unavailable", "The conversation that created this job no longer exists."), await f.DecisionAsync(orphan));

            async Task<string?> NothingAsync(Guid ended)
            {
                Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
                var (delivery, detail) = await f.DecisionAsync(ended);
                Assert.Equal("nothing", delivery);
                return detail;
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner);
        }
    }

    // The scheduler's cancellation at the job's maximum duration loses the run's result: it is reported like a failure (once
    // until a run gets through), while a person's Stop of a run still adds nothing.
    [PostgreSqlFact]
    public async Task ATimedOutRunIsReportedOnceWhileAStoppedRunAddsNothing()
    {
        var f = await CreateAsync("timeout");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (_, creating) = await f.ConversationAsync();
            var job = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Sweep the listings.", originRun: creating), DateTime.UtcNow, token)).Job!;

            var timedOut = await TimedOutAsync();
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(timedOut)).Delivery);
            Assert.EndsWith($"\n\nThe scheduled run reached its {ScheduledRunTimeLimit.Minutes(60)} limit before it finished, so it has no result this time.",
                await ScalarAsync<string>(f.Cs, "SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.request_id=@request",
                    ("request", CronDelivery.NoticeRequestId(timedOut))), StringComparison.Ordinal);

            Assert.Equal("The run ran out of time after a failure or timeout; the first of that series was reported.", await NothingAsync(await TimedOutAsync()));
            Assert.Equal("The job failed again; its first failure was reported.",
                await NothingAsync(await f.RunAsync(job.Id, "failed", null, "Provider unavailable.")));
            Assert.Equal("The run ran out of time after a failure or timeout; the first of that series was reported.",
                await NothingAsync(await TimedOutAsync()));
            Assert.Equal("The run was cancelled.", await NothingAsync(await f.RunAsync(job.Id, "cancelled", "Partial.")));

            async Task<Guid> TimedOutAsync()
            {
                var run = await f.RunAsync(job.Id, "cancelled", null);
                await ExecuteAsync(f.Cs, "UPDATE cron_job_runs SET cancellation_requested_at=clock_timestamp(), timed_out_at=clock_timestamp() WHERE run_id=@run",
                    ("run", run));
                return run;
            }

            async Task<string?> NothingAsync(Guid ended)
            {
                Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
                var (delivery, detail) = await f.DecisionAsync(ended);
                Assert.Equal("nothing", delivery);
                return detail;
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner);
        }
    }

    // The server-side message queue (docs/api.md#the-message-queue) and a scheduled result on one conversation: the
    // result is a notice, never an entry of the queue. It waits while the person's queued messages are sent, one turn
    // each, and is shown when the conversation is idle; its notice run is a wake turn that takes no queued message
    // and whose end sends nothing.
    [PostgreSqlFact]
    public async Task AScheduledResultWaitsForTheMessageQueueToDrainAndIsAWakeNoticeOutsideIt()
    {
        var f = await CreateAsync("queue");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, creating) = await f.ConversationAsync();
            var job = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Check the build.", originRun: creating), DateTime.UtcNow, token)).Job!;
            var result = await f.RunAsync(job.Id, "succeeded", "The build is green.");
            // A turn is running in the origin and a message waits behind it.
            var working = Guid.NewGuid();
            await ExecuteAsync(f.Cs, """
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Work');
                INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,'queue-1','Queued follow-up','queued','pending');
                """, ("run", working), ("owner", f.Owner), ("conversation", conversation));
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());

            // The turn ends: its commit sends the queued message, so the conversation is still mid-turn and the result waits.
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", working));
            var promoted = await ScalarAsync<Guid>(f.Cs, "SELECT id FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running')",
                ("conversation", conversation));
            Assert.Equal("Queued follow-up", await ScalarAsync<string>(f.Cs, "SELECT content FROM messages WHERE run_id=@run AND run_sequence=0", ("run", promoted)));
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            Assert.Null((await f.DecisionAsync(result)).Delivery);

            // The queue has drained and the conversation is idle: the notice is shown, as a wake turn after the queued one.
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", promoted));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("delivered", "Shown in the conversation that created this job."), await f.DecisionAsync(result));
            var notice = await ScalarAsync<Guid>(f.Cs, "SELECT id FROM runs WHERE conversation_id=@conversation AND request_id=@request AND status='succeeded'",
                ("conversation", conversation), ("request", CronDelivery.NoticeRequestId(result)));
            // The transcript marks it as Harness's own turn (the run read model's wake flag), and the queued turn is not one.
            Assert.True(await ScalarAsync<bool>(f.Cs, $"SELECT {(global::RunResponse.WakeSql("runs"))} FROM runs WHERE id=@run", ("run", notice)));
            Assert.False(await ScalarAsync<bool>(f.Cs, $"SELECT {(global::RunResponse.WakeSql("runs"))} FROM runs WHERE id=@run", ("run", promoted)));
            Assert.True(await ScalarAsync<bool>(f.Cs, "SELECT (SELECT created_at FROM runs WHERE id=@notice) > (SELECT created_at FROM runs WHERE id=@promoted)",
                ("notice", notice), ("promoted", promoted)));
            // Nothing was queued behind the notice and its end started nothing.
            Assert.Equal(0L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM run_steering_requests WHERE run_id=@run OR promoted_run_id=@run", ("run", notice)));
            Assert.Equal(0L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running')",
                ("conversation", conversation)));
            Assert.Equal(4L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM runs WHERE conversation_id=@conversation", ("conversation", conversation)));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner);
        }
    }

    [PostgreSqlFact]
    public async Task AChannelOriginGetsOneOutboxMessageWithItsBindingsLineageAndAOneShotWaitsForIt()
    {
        var f = await CreateAsync("channel");
        var token = TestContext.Current.CancellationToken;
        var account = Guid.NewGuid();
        try
        {
            var (bound, binding, textEvent, voiceEvent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(f.Cs, """
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@bound,@owner,@agent,'Bound');
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,authentication_display_name,enabled)
                    VALUES(@account,@owner,'Cloak','cloak','{}'::jsonb,'authenticated','bot',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                        native_scope_id,native_conversation_id,channel_mode)
                    VALUES(@binding,@owner,@account,@agent,@bound,'Build room','group','server','room','text');
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,binding_id,event_key,kind,conversation_kind,native_scope_id,
                        native_conversation_id,native_user_id,native_message_id,native_group_id,content,channel_mode,status,conversation_id)
                    VALUES(@text_event,@owner,@account,@binding,'message:text','message','group','server','room','person','m1','group','Check the build every 30 minutes','text','received',@bound),
                          (@voice_event,@owner,@account,NULL,'message:voice','message','group','server','voice-room','person','m2','group','Remind me','voice','received',@bound);
                """, ("owner", f.Owner), ("agent", f.Agent), ("account", account), ("bound", bound), ("binding", binding),
                ("text_event", textEvent), ("voice_event", voiceEvent));
            var creating = Guid.NewGuid();
            await ExecuteAsync(f.Cs, """
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at,channel_origin_event_id)
                    VALUES(@run,@owner,@bound,'succeeded',clock_timestamp(),clock_timestamp(),@event)
                """, ("run", creating), ("owner", f.Owner), ("bound", bound), ("event", textEvent));
            var job = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Check the build.", oneShot: true, originRun: creating), DateTime.UtcNow, token)).Job!;
            // The origin is named by the binding, never by an ID.
            Assert.Equal(new CronOrigin("channel", "Build room", true), job.Origin);
            Assert.True(job.DeliverToOrigin);

            // A job the scheduled run itself creates reports to the same place.
            var first = await f.RunAsync(job.Id, "succeeded", "Green.");
            var nested = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Follow up.", originRun: first), DateTime.UtcNow, token)).Job!;
            Assert.Equal(new CronOrigin("channel", "Build room", true), nested.Origin);

            // The one-shot is not finished until its result is decided and has left the outbox.
            Assert.False(await FinishedAsync());
            // A reconnect since the job was created: the message carries the connection as it is now.
            await ExecuteAsync(f.Cs, "UPDATE channel_accounts SET connection_generation=connection_generation+3 WHERE id=@account", ("account", account));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("delivered", "Posted to the channel that created this job."), await f.DecisionAsync(first));
            Assert.True(await ScalarAsync<bool>(f.Cs, """
                SELECT o.status='queued' AND o.source_event_id IS NULL AND o.binding_id=@binding AND o.conversation_kind='group'
                   AND o.native_scope_id='server' AND o.native_conversation_id='room' AND o.native_target_user_id IS NULL
                   AND o.content='[Scheduled: Check the build.]' || chr(10) || 'Green.'
                   AND o.route_generation=(SELECT generation FROM channel_routes WHERE binding_id=@binding)
                   AND o.connection_generation=(SELECT connection_generation FROM channel_accounts WHERE id=@account)
                FROM channel_outbox o WHERE o.source_cron_run_id=@run
                """, ("binding", binding), ("account", account), ("run", first)));
            Assert.False(await FinishedAsync());
            Assert.Equal("Queued for the channel.", (await f.Store.GetAsync(f.Owner, job.Id, token))!.LastRun!.DeliveryDetail);
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET status='failed', last_error='The reply was older than the reply age limit.' WHERE source_cron_run_id=@run", ("run", first));
            Assert.True(await FinishedAsync());
            var failed = (await f.Store.GetAsync(f.Owner, job.Id, token))!.LastRun!;
            Assert.Equal(("unavailable", "The channel message was not sent. The reply was older than the reply age limit."), (failed.Delivery, failed.DeliveryDetail));

            // The channel takes one scheduled message every five minutes: a result that ends sooner waits, and when a newer
            // one of the same job is waiting too, only the newest is posted.
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET status='sent' WHERE source_cron_run_id=@run", ("run", first));
            var early = await f.RunAsync(nested.Id, "succeeded", "Still green.");
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            var newest = await f.RunAsync(nested.Id, "succeeded", "Red since 14:02.");
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            Assert.Null((await f.DecisionAsync(early)).Delivery);
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=created_at - interval '6 minutes' WHERE source_cron_run_id=@run", ("run", first));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(newest)).Delivery);
            // The earlier one is settled once the newer one was posted, not before.
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("nothing", (await f.DecisionAsync(early)).Delivery);
            Assert.StartsWith("A newer result of this job was posted instead", (await f.DecisionAsync(early)).Detail, StringComparison.Ordinal);
            Assert.Equal(2L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM channel_outbox WHERE owner_user_id=@owner", ("owner", f.Owner)));
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=created_at - interval '6 minutes' WHERE owner_user_id=@owner", ("owner", f.Owner));

            // A newer run with nothing to report does not take a waiting result's place: the result is still posted.
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=clock_timestamp() WHERE source_cron_run_id=@run", ("run", newest));
            var alert = await f.RunAsync(nested.Id, "succeeded", "Disk almost full.");
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            var quiet = await f.RunAsync(nested.Id, "succeeded", "NO_REPLY");
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("nothing", "The run had nothing to report."), await f.DecisionAsync(quiet));
            Assert.Null((await f.DecisionAsync(alert)).Delivery);
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=created_at - interval '6 minutes' WHERE owner_user_id=@owner", ("owner", f.Owner));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(alert)).Delivery);
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=created_at - interval '6 minutes' WHERE owner_user_id=@owner", ("owner", f.Owner));

            // A job that posts to a multi-user channel without memory lookups cannot look memory up either.
            Assert.False(await ScalarAsync<bool>(f.Cs, "SELECT harness_memory_lookups_blocked(@owner, @conversation)", ("owner", f.Owner), ("conversation", nested.ConversationId)));
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET multi_user=TRUE WHERE id=@binding", ("binding", binding));
            Assert.True(await ScalarAsync<bool>(f.Cs, "SELECT harness_memory_lookups_blocked(@owner, @conversation)", ("owner", f.Owner), ("conversation", nested.ConversationId)));
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET allow_memory_lookups=TRUE WHERE id=@binding", ("binding", binding));
            Assert.False(await ScalarAsync<bool>(f.Cs, "SELECT harness_memory_lookups_blocked(@owner, @conversation)", ("owner", f.Owner), ("conversation", nested.ConversationId)));

            // And it runs under the binding's tool switches, following later changes; a job that does not deliver does not.
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET disabled_tools=ARRAY['exec','web_search'] WHERE id=@binding", ("binding", binding));
            Assert.Equal(["exec", "web_search"], await ScalarAsync<string[]>(f.Cs, "SELECT harness_run_disabled_tools(@owner, @conversation)", ("owner", f.Owner), ("conversation", nested.ConversationId)));
            Assert.Equal(["exec", "web_search", "ledger"], await ScalarAsync<string[]>(f.Cs, "SELECT harness_run_tool_exclusions(@owner, @conversation)", ("owner", f.Owner), ("conversation", nested.ConversationId)));
            var switched = await f.RunAsync(nested.Id, "succeeded", "NO_REPLY");
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='queued', completed_at=NULL, started_at=NULL WHERE id=@run", ("run", switched));
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET disabled_tools=ARRAY['exec'] WHERE id=@binding", ("binding", binding));
            Assert.Equal(["exec", "ledger"], await ScalarAsync<string[]>(f.Cs, "SELECT harness_run_tool_exclusions(@owner, @conversation)", ("owner", f.Owner), ("conversation", nested.ConversationId)));
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='succeeded', started_at=created_at, completed_at=clock_timestamp() WHERE id=@run", ("run", switched));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            var keepsToItself = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Quiet.", originRun: creating, deliver: false), DateTime.UtcNow, token)).Job!;
            Assert.Empty(await ScalarAsync<string[]>(f.Cs, "SELECT harness_run_disabled_tools(@owner, @conversation)", ("owner", f.Owner), ("conversation", keepsToItself.ConversationId)));
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET disabled_tools='{}' WHERE id=@binding", ("binding", binding));

            // A disabled binding, and one pointed at another channel, end delivery; the job says so before it runs.
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET enabled=FALSE WHERE id=@binding", ("binding", binding));
            Assert.Equal(new CronOrigin("channel", "Build room", false), (await f.Store.GetAsync(f.Owner, nested.Id, token))!.Origin);
            var unreachable = await f.RunAsync(nested.Id, "succeeded", "Green again.");
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("unavailable", "The channel that created this job is disabled, removed or bound elsewhere."), await f.DecisionAsync(unreachable));
            Assert.Equal(3L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM channel_outbox WHERE owner_user_id=@owner", ("owner", f.Owner)));

            // Created in a voice session: results are never spoken.
            var voiceRun = Guid.NewGuid();
            await ExecuteAsync(f.Cs, """
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at,channel_origin_event_id)
                    VALUES(@run,@owner,@bound,'succeeded',clock_timestamp(),clock_timestamp(),@event)
                """, ("run", voiceRun), ("owner", f.Owner), ("bound", bound), ("event", voiceEvent));
            var spoken = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Remind me.", originRun: voiceRun), DateTime.UtcNow, token)).Job!;
            Assert.Equal("voice", spoken.Origin!.Kind);
            Assert.False(spoken.Origin.Available);
            Assert.False(spoken.DeliverToOrigin);
            // Delivery cannot be turned on for it by an edit either: the run is told nothing and nothing waits on a decision.
            spoken = (await f.Store.UpdateAsync(f.Owner, spoken.Id, spoken.Revision, f.Input(spoken.Prompt, deliver: true), DateTime.UtcNow, token)).Job!;
            Assert.False(spoken.DeliverToOrigin);
            var reminder = await f.RunAsync(spoken.Id, "succeeded", "Time to stretch.");
            Assert.Equal(spoken.Prompt, await ScalarAsync<string>(f.Cs, "SELECT content FROM messages WHERE run_id=@run AND role='user'", ("run", reminder)));
            Assert.Equal(CronDelivery.Outcome.None, await f.DeliverAsync());
            Assert.Null((await f.DecisionAsync(reminder)).Delivery);

            Task<bool> FinishedAsync() => ScalarAsync<bool>(f.Cs,
                $"SELECT {CronJobStore.FinishedOneShotSql} FROM cron_jobs j WHERE j.id=@job", ("job", job.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner);
        }
    }

    // A job added in the Cron view, posting to a text channel binding chosen there: one message to the binding's route,
    // with the same spacing, newest-only and NO_REPLY rules as an origin channel; the binding's memory-lookup rule and tool
    // switches govern its runs; a binding that stops being reachable is reported with why, and nothing guesses another place.
    [PostgreSqlFact]
    public async Task AChosenChannelBindingTakesResultsThroughItsRouteUnderItsMemoryRule()
    {
        var f = await CreateAsync("binding");
        var token = TestContext.Current.CancellationToken;
        var (account, bound, binding, voice, voiceBound, otherAgent, otherBound) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        try
        {
            await ExecuteAsync(f.Cs, """
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@other_agent,@owner,'Virrel','Virrel');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@bound,@owner,@agent,'Ops'),(@voice_bound,@owner,@agent,'Lounge'),
                    (@other_bound,@owner,@other_agent,'Ops for Virrel');
                INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,authentication_display_name,enabled)
                    VALUES(@account,@owner,'Cloak','cloak','{}'::jsonb,'authenticated','bot',TRUE);
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                        native_scope_id,native_conversation_id,native_thread_id,channel_mode,multi_user)
                    VALUES(@binding,@owner,@account,@agent,@bound,'Ops room','group','server','ops','thread-7','text',TRUE),
                          (@voice,@owner,@account,@agent,@voice_bound,'Lounge','group','server','lounge',NULL,'voice',FALSE);
                """, ("owner", f.Owner), ("agent", f.Agent), ("other_agent", otherAgent), ("account", account), ("bound", bound),
                ("voice_bound", voiceBound), ("other_bound", otherBound), ("binding", binding), ("voice", voice));

            // The thread is offered; the voice channel is listed after it with why it is not.
            Assert.Equal([new CronDeliveryChannel(binding, "Ops room", null, true, true, null),
                    new CronDeliveryChannel(voice, "Lounge", null, false, false, "This is a voice channel; results are never spoken.")],
                (await f.Store.ListDeliveryChannelsAsync(f.Owner, f.Agent, token))!);
            Assert.Null(await f.Store.ListDeliveryChannelsAsync(f.Owner, Guid.NewGuid(), token));
            var spoken = await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Speak.") with { DeliveryBindingId = voice }, DateTime.UtcNow, token);
            Assert.Equal((CronMutationStatus.Invalid, "voice_binding"), (spoken.Status, spoken.Code));

            var job = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Check the build.") with { DeliveryBindingId = binding }, DateTime.UtcNow, token)).Job!;
            Assert.Equal(new CronDeliveryBinding(binding, "Ops room", null, true, null), job.DeliveryBinding);
            Assert.False(job.DeliverToOrigin);
            Assert.Null(job.Origin);

            // Privacy: the channel is multi-user without memory lookups, so the job's runs cannot look memory up either; the
            // binding's tool switches apply too. A job that delivers nowhere keeps both.
            Assert.True(await ScalarAsync<bool>(f.Cs, "SELECT harness_memory_lookups_blocked(@owner, @conversation)", ("owner", f.Owner), ("conversation", job.ConversationId)));
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET disabled_tools=ARRAY['exec'] WHERE id=@binding", ("binding", binding));
            var exclusions = await ScalarAsync<string[]>(f.Cs,
                "SELECT harness_run_tool_exclusions(@owner, @conversation)", ("owner", f.Owner), ("conversation", job.ConversationId));
            Assert.Equal(["exec", .. MultiUserMemoryLookups.RetrievalTools, "ledger"], exclusions);
            var local = (await f.Store.CreateAsync(f.Owner, f.Agent, f.Input("Local."), DateTime.UtcNow, token)).Job!;
            Assert.Equal(["ledger"], await ScalarAsync<string[]>(f.Cs, "SELECT harness_run_tool_exclusions(@owner, @conversation)", ("owner", f.Owner), ("conversation", local.ConversationId)));

            // The run is told its reply goes to a channel, and the result is one message to the binding's route.
            var first = await f.RunAsync(job.Id, "succeeded", "Green.");
            Assert.Equal(job.Prompt + CronDelivery.ChannelRunNote, await ScalarAsync<string>(f.Cs, "SELECT content FROM messages WHERE run_id=@run AND role='user'", ("run", first)));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("delivered", "Posted to the channel “Ops room”."), await f.DecisionAsync(first));
            Assert.True(await ScalarAsync<bool>(f.Cs, """
                SELECT o.status='queued' AND o.source_event_id IS NULL AND o.binding_id=@binding AND o.conversation_kind='group'
                   AND o.native_scope_id='server' AND o.native_conversation_id='ops' AND o.native_thread_id='thread-7'
                   AND o.native_target_user_id IS NULL AND o.content='[Scheduled: Check the build.]' || chr(10) || 'Green.'
                   AND o.route_generation=(SELECT generation FROM channel_routes WHERE binding_id=@binding)
                FROM channel_outbox o WHERE o.source_cron_run_id=@run
                """, ("binding", binding), ("run", first)));

            // Five minutes between scheduled messages to the binding, newest only, and NO_REPLY posts nothing.
            var early = await f.RunAsync(job.Id, "succeeded", "Still green.");
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            var quiet = await f.RunAsync(job.Id, "succeeded", "NO_REPLY");
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal(("nothing", "The run had nothing to report."), await f.DecisionAsync(quiet));
            var newest = await f.RunAsync(job.Id, "succeeded", "Red since 14:02.");
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=created_at - interval '6 minutes' WHERE owner_user_id=@owner", ("owner", f.Owner));
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(newest)).Delivery);
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.StartsWith("A newer result of this job was posted instead", (await f.DecisionAsync(early)).Detail, StringComparison.Ordinal);
            await ExecuteAsync(f.Cs, "UPDATE channel_outbox SET created_at=created_at - interval '6 minutes' WHERE owner_user_id=@owner", ("owner", f.Owner));

            // Unreachable: each reason in one line, before a run (the job) and for it (the decision); nothing is queued.
            var outbox = await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM channel_outbox WHERE owner_user_id=@owner", ("owner", f.Owner));
            foreach (var (change, reason) in new[]
            {
                ("UPDATE channel_bindings SET enabled=FALSE WHERE id=@binding", "This channel binding is disabled."),
                ("UPDATE channel_bindings SET channel_mode='voice', multi_user=FALSE, native_thread_id=NULL WHERE id=@binding", "This is a voice channel; results are never spoken."),
                ("UPDATE channel_bindings SET agent_id=@other_agent, conversation_id=@other_bound WHERE id=@binding", "This channel binding now belongs to another agent."),
            })
            {
                await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET enabled=TRUE, channel_mode='text', multi_user=TRUE, native_thread_id='thread-7', agent_id=@agent, conversation_id=@bound WHERE id=@binding",
                    ("binding", binding), ("agent", f.Agent), ("bound", bound));
                await ExecuteAsync(f.Cs, change, ("binding", binding), ("other_agent", otherAgent), ("other_bound", otherBound));
                Assert.Equal(reason, (await f.Store.GetAsync(f.Owner, job.Id, token))!.DeliveryBinding!.Unavailable);
                var unreachable = await f.RunAsync(job.Id, "succeeded", "Green again.");
                Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
                Assert.Equal(("unavailable", reason), await f.DecisionAsync(unreachable));
            }
            Assert.Equal(outbox, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM channel_outbox WHERE owner_user_id=@owner", ("owner", f.Owner)));
            Assert.DoesNotContain((await f.Store.ListDeliveryChannelsAsync(f.Owner, f.Agent, token))!, channel => channel.Unavailable is null);
            // The memory rule follows the chosen binding while it is unreachable too.
            Assert.True(await ScalarAsync<bool>(f.Cs, "SELECT harness_memory_lookups_blocked(@owner, @conversation)", ("owner", f.Owner), ("conversation", job.ConversationId)));

            // Choosing nowhere ends delivery and the rules it brought; the binding removed clears the choice.
            job = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input(job.Prompt, deliver: false), DateTime.UtcNow, token)).Job!;
            Assert.Null(job.DeliveryBinding);
            Assert.False(await ScalarAsync<bool>(f.Cs, "SELECT harness_memory_lookups_blocked(@owner, @conversation)", ("owner", f.Owner), ("conversation", job.ConversationId)));
            await ExecuteAsync(f.Cs, "UPDATE channel_bindings SET agent_id=@agent, conversation_id=@bound WHERE id=@binding",
                ("binding", binding), ("agent", f.Agent), ("bound", bound));
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input(job.Prompt) with { DeliveryBindingId = binding }, DateTime.UtcNow, token)).Job!;
            Assert.NotNull(job.DeliveryBinding);

            // A result still waiting (the five-minute spacing) when the destination changes is not posted to the new one: its
            // run was told about, and ran under the memory rule of, the old one.
            var (second, secondBound) = (Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(f.Cs, """
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@second_bound,@owner,@agent,'Ops two');
                INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                        native_scope_id,native_conversation_id,channel_mode)
                    VALUES(@second,@owner,@account,@agent,@second_bound,'Ops two','group','server','ops-two','text');
                """, ("owner", f.Owner), ("agent", f.Agent), ("account", account), ("second", second), ("second_bound", secondBound));
            var posted = await f.RunAsync(job.Id, "succeeded", "Posted.");
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(posted)).Delivery);
            var waiting = await f.RunAsync(job.Id, "succeeded", "Waiting.");
            Assert.Equal(CronDelivery.Outcome.Deferred, await f.DeliverAsync());
            job = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input(job.Prompt) with { DeliveryBindingId = second }, DateTime.UtcNow, token)).Job!;
            Assert.Equal(("nothing", "Where results go changed after this run ended."), await f.DecisionAsync(waiting));
            Assert.Equal(CronDelivery.Outcome.None, await f.DeliverAsync());
            Assert.Equal(0L, await ScalarAsync<long>(f.Cs, "SELECT count(*) FROM channel_outbox WHERE source_cron_run_id=@run", ("run", waiting)));
            // Keeping the destination settles nothing.
            var kept = await f.RunAsync(job.Id, "succeeded", "Kept.");
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input("Check the build again.") with { DeliveryBindingId = second }, DateTime.UtcNow, token)).Job!;
            Assert.Null((await f.DecisionAsync(kept)).Delivery);
            Assert.Equal(CronDelivery.Outcome.Decided, await f.DeliverAsync());
            Assert.Equal("delivered", (await f.DecisionAsync(kept)).Delivery);
            job = (await f.Store.UpdateAsync(f.Owner, job.Id, job.Revision, f.Input(job.Prompt) with { DeliveryBindingId = binding }, DateTime.UtcNow, token)).Job!;
            await ExecuteAsync(f.Cs, "DELETE FROM channel_bindings WHERE id=@binding", ("binding", binding));
            job = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            Assert.Null(job.DeliveryBinding);
            Assert.False(job.DeliverToOrigin);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner);
        }
    }

    [PostgreSqlFact]
    public async Task PauseHoldsEveryOccurrenceAndResumeSkipsWhatWasMissedAndACalendarJobRunsAtItsWallClockTime()
    {
        var f = await CreateAsync("pause");
        var token = TestContext.Current.CancellationToken;
        try
        {
            // Wednesday 4 November 2026, 10:00 in New York (15:00Z).
            var now = new DateTime(2026, 11, 4, 15, 0, 0, DateTimeKind.Utc);
            var job = (await f.Store.CreateAsync(f.Owner, f.Agent,
                f.Input("Stand-up reminder.") with { LocalTime = new TimeOnly(9, 0), Weekdays = CronSchedule.Weekdays, CalendarSet = true }, now, token)).Job!;
            Assert.Equal((new TimeOnly(9, 0), CronSchedule.Weekdays), (job.LocalTime!.Value, job.Weekdays!.Value));
            Assert.Equal(new DateTime(2026, 11, 5, 14, 0, 0, DateTimeKind.Utc), job.NextRunAt);

            // Paused over Thursday's and Friday's runs: nothing is admitted, Run now is refused, the definition is unchanged.
            Assert.Equal(CronMutationStatus.Succeeded, await f.Store.SetPausedAsync(f.Owner, job.Id, true, now, token));
            Assert.Equal(CronMutationStatus.Conflict, await f.Store.SetPausedAsync(f.Owner, job.Id, true, now, token));
            Assert.Equal(CronMutationStatus.NotFound, await f.Store.SetPausedAsync(f.Owner, Guid.NewGuid(), true, now, token));
            var saturday = new DateTime(2026, 11, 7, 15, 0, 0, DateTimeKind.Utc);
            Assert.DoesNotContain(f.Owner, (await f.Store.ReadScheduleAsync(saturday, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.False((await f.Store.ProcessOneAsync(f.Owner, saturday, token)).Progressed);
            Assert.Equal(CronMutationStatus.Paused, await f.Store.RunNowAsync(f.Owner, job.Id, saturday, token));
            var paused = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            Assert.NotNull(paused.PausedAt);
            Assert.Equal(job.Revision, paused.Revision);

            // Resumed on Saturday: the missed runs are not made up; the next is Monday 09:00.
            Assert.Equal(CronMutationStatus.Succeeded, await f.Store.SetPausedAsync(f.Owner, job.Id, false, saturday, token));
            Assert.Equal(CronMutationStatus.Conflict, await f.Store.SetPausedAsync(f.Owner, job.Id, false, saturday, token));
            var resumed = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            Assert.Null(resumed.PausedAt);
            Assert.False(resumed.Pending);
            Assert.Equal(new DateTime(2026, 11, 9, 14, 0, 0, DateTimeKind.Utc), resumed.NextRunAt);

            // Monday's run is admitted and the schedule moves to Tuesday 09:00, not by the stored interval.
            var monday = new DateTime(2026, 11, 9, 14, 0, 5, DateTimeKind.Utc);
            Assert.Contains(f.Owner, (await f.Store.ReadScheduleAsync(monday, TimeSpan.FromSeconds(5), token)).DueOwners);
            Assert.NotNull((await f.Store.ProcessOneAsync(f.Owner, monday, token)).QueuedRunId);
            Assert.Equal(new DateTime(2026, 11, 10, 14, 0, 0, DateTimeKind.Utc), (await f.Store.GetAsync(f.Owner, job.Id, token))!.NextRunAt);
            await ExecuteAsync(f.Cs, "UPDATE runs SET status='succeeded', started_at=created_at, completed_at=clock_timestamp() WHERE conversation_id=@conversation",
                ("conversation", resumed.ConversationId));

            // An edit that names no schedule keeps the calendar; one that names an interval drops it.
            var current = (await f.Store.GetAsync(f.Owner, job.Id, token))!;
            var kept = (await f.Store.UpdateAsync(f.Owner, job.Id, current.Revision, f.Input("Stand-up reminder, please."), monday, token)).Job!;
            Assert.Equal((new TimeOnly(9, 0), CronSchedule.Weekdays, current.NextRunAt), (kept.LocalTime!.Value, kept.Weekdays!.Value, kept.NextRunAt));
            var weekend = (await f.Store.UpdateAsync(f.Owner, job.Id, kept.Revision,
                f.Input(kept.Prompt) with { LocalTime = new TimeOnly(18, 30), Weekdays = 96, CalendarSet = true }, monday, token)).Job!;
            Assert.Equal(new DateTime(2026, 11, 14, 23, 30, 0, DateTimeKind.Utc), weekend.NextRunAt);
            // A calendar sets its own next run, also when the edit names no schedule and so keeps it.
            var chosen = await f.Store.UpdateAsync(f.Owner, job.Id, weekend.Revision, f.Input(kept.Prompt) with { NextRunAt = monday.AddDays(1) }, monday, token);
            Assert.Equal((CronMutationStatus.Invalid, CronJobStore.CalendarNextRunError), (chosen.Status, chosen.Error));
            var interval = (await f.Store.UpdateAsync(f.Owner, job.Id, weekend.Revision, f.Input(kept.Prompt) with { CalendarSet = true }, monday, token)).Job!;
            Assert.Null(interval.LocalTime);
            Assert.Null(interval.Weekdays);
            Assert.Equal(monday.AddSeconds(3_600), interval.NextRunAt);

            // An interval job keeps its anchor across a pause: resumed off its cadence, it runs at the next time on it.
            Assert.Equal(CronMutationStatus.Succeeded, await f.Store.SetPausedAsync(f.Owner, job.Id, true, monday, token));
            Assert.Equal(CronMutationStatus.Succeeded, await f.Store.SetPausedAsync(f.Owner, job.Id, false, monday.AddSeconds(3_600 * 5 + 900), token));
            Assert.Equal(monday.AddSeconds(3_600 * 6), (await f.Store.GetAsync(f.Owner, job.Id, token))!.NextRunAt);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(f.Cs, f.Owner);
        }
    }
}
