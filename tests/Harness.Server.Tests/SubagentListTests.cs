using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The parent conversation's live subagent list (SubagentStore.ReadListAsync), carried by its
// conversation-state snapshot: statuses, the latest provider call's output rate, bounds, owner
// scoping, the rewind mask, the current-turn visibility rule and parent notifications.
public sealed partial class SubagentStoreTests
{
    private const string RateMetrics = "{\"outputTokens\":120,\"generationMilliseconds\":2000,\"derivedOutputTokensPerSecond\":60}";

    [PostgreSqlFact]
    public async Task ListReportsStatusesLatestOutputRateAndBoundedErrorsNewestFirst()
    {
        await WithStore(async f =>
        {
            Assert.Null(await f.List());
            var queued = await f.Create();
            var running = await f.Create();
            var completed = await f.Create();
            var failed = await f.Create();
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp(),provider_metrics=@metrics::jsonb WHERE id=@child",
                ("child", running.Id), ("metrics", RateMetrics));
            await f.Finish(completed, "succeeded", "Done.");
            await f.Finish(failed, "failed", "Partial.");
            // Settled children leave the active capacity, so the fixture can delegate two more.
            await f.Store.SettleAsync(f.Parent.OwnerUserId, completed.Id, f.Token);
            await f.Store.SettleAsync(f.Parent.OwnerUserId, failed.Id, f.Token);
            await f.Execute("UPDATE runs SET error=@error WHERE id=@child", ("child", failed.Id), ("error", new string('e', 1_000)));
            var waiting = await f.Create();
            var cancelled = await f.Create();
            await f.Finish(waiting, "succeeded", "Which environment?");
            await f.Execute("""
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,provider_result_content,
                    command,status,exit_code,requested_at,completed_at)
                VALUES(gen_random_uuid(),@owner,@agent,@child_conversation,@child,1,1,'ask',gen_random_uuid(),'ask_user',
                    '{"prompt":"Which environment?","choices":[{"label":"Staging"},{"label":"Production"}]}',
                    '{"status":"awaiting_user"}','ask_user','succeeded',0,now(),now());
                """, ("child", waiting.Id), ("child_conversation", waiting.Conversation));
            await f.Finish(cancelled, "cancelled", "Stopped.");

            var list = (await f.List())!;
            Assert.False(list.Truncated);
            Assert.Equal([cancelled.Id, waiting.Id, failed.Id, completed.Id, running.Id, queued.Id], list.Items.Select(item => item.Id));
            Assert.Equal(["cancelled", "waiting", "failed", "completed", "running", "queued"], list.Items.Select(item => item.Status));
            Assert.All(list.Items, item => Assert.Equal("Boundary audit", item.Title));
            Assert.Equal(running.Conversation, list.Items[4].ConversationId);
            Assert.Equal(60d, list.Items[4].OutputTokensPerSecond);
            Assert.All(list.Items.Where(item => item.Id != running.Id), item => Assert.Null(item.OutputTokensPerSecond));
            Assert.Null(list.Items[5].StartedAt);
            Assert.NotNull(list.Items[4].StartedAt);
            Assert.Null(list.Items[4].CompletedAt);
            Assert.NotNull(list.Items[3].CompletedAt);
            Assert.True(list.Items[2].Error!.Length <= SubagentStore.MaximumListedErrorCharacters);
            Assert.StartsWith("eee", list.Items[2].Error);
            Assert.Null(list.Items[3].Error);

            // Unconfirmed cleanup is a failure with its diagnostic, whatever the run's own outcome.
            await f.Execute("UPDATE subagent_tasks SET settled_at=NULL WHERE id=@child", ("child", completed.Id));
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, completed.Id, f.Token);
            var cleanup = (await f.List())!.Items.Single(item => item.Id == completed.Id);
            Assert.Equal("failed", cleanup.Status);
            Assert.Contains("quarantined", cleanup.Error);

            // Owner scoping: another owner sees nothing of this conversation.
            Assert.Null(await f.List(Guid.NewGuid()));
        });
    }

    [PostgreSqlFact]
    public async Task ListIsBoundedNewestFirstAndKeepsActiveChildrenWhenTruncated()
    {
        await WithStore(async f =>
        {
            var active = await f.Create();
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", active.Id));
            // Older-looking active child: it must survive truncation although newer finished children exist.
            await f.Execute("UPDATE subagent_tasks SET created_at=clock_timestamp()-interval '10 minutes' WHERE id=@child", ("child", active.Id));
            // More children than one run may create: earlier ones move to a continuation run of the same turn.
            var continuation = await f.ParentRun("succeeded", continuation: true);
            var finished = new List<Guid>();
            for (var i = 0; i < SubagentStore.MaximumListed + 2; i++)
            {
                if (i == SubagentStore.MaximumPerRun - 2)
                    await f.Execute("UPDATE subagent_tasks SET parent_run_id=@continuation WHERE parent_run_id=@run AND id<>@active",
                        ("continuation", continuation), ("active", active.Id));
                var child = await f.Create();
                await f.Finish(child, "succeeded", "Done " + i);
                await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
                await f.Execute("UPDATE subagent_tasks SET created_at=clock_timestamp()-make_interval(secs=>@offset) WHERE id=@child",
                    ("child", child.Id), ("offset", (double)(SubagentStore.MaximumListed + 2 - i)));
                finished.Add(child.Id);
            }
            var list = (await f.List())!;
            Assert.True(list.Truncated);
            Assert.Equal(SubagentStore.MaximumListed, list.Items.Count);
            Assert.Equal(active.Id, list.Items[^1].Id);
            Assert.Equal(Enumerable.Reverse(finished).Take(SubagentStore.MaximumListed - 1), list.Items.Take(SubagentStore.MaximumListed - 1).Select(item => item.Id));
            Assert.Equal(list.Items.OrderByDescending(item => item.CreatedAt).Select(item => item.Id), list.Items.Select(item => item.Id));
        });
    }

    [PostgreSqlFact]
    public async Task FinishedChildrenStayListedThroughContinuationsUntilTheNextTurnStarts()
    {
        await WithStore(async f =>
        {
            var finished = await f.Create();
            var active = await f.Create();
            await f.Finish(finished, "succeeded", "Report.");
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", active.Id));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, finished.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal(1L, await f.WakeCount(finished.Id));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");

            // The report resumes the parent: a continuation run of the same turn keeps the finished child listed.
            var continuation = await f.ParentRun("running");
            await f.Execute("""
                UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='turn',delivered_run_id=@continuation
                WHERE kind='subagent' AND source_id=@child;
                """, ("continuation", continuation), ("child", finished.Id));
            Assert.Equal([active.Id, finished.Id], (await f.List())!.Items.Select(item => item.Id));
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@continuation", ("continuation", continuation));

            // A queued next turn has not started: nothing changes yet.
            var next = await f.ParentRun("queued");
            Assert.Equal([active.Id, finished.Id], (await f.List())!.Items.Select(item => item.Id));

            // It starts: only the still-active child of the earlier turn remains.
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@next", ("next", next));
            Assert.Equal([active.Id], (await f.List())!.Items.Select(item => item.Id));
            await f.Finish(active, "succeeded", "Late report.");
            Assert.Null(await f.List());
        });
    }

    [PostgreSqlFact]
    public async Task ChildrenCreatedInRewoundTurnsAreNeverListed()
    {
        await WithStore(async f =>
        {
            var visible = await f.Create();
            var hiddenByPrefix = await f.Create();
            // A rewind to a tool-group boundary keeps only the prefix of the run: the later creation receipt is hidden.
            var visibleThrough = (int)(await f.Scalar("SELECT run_sequence FROM tool_executions WHERE id=(SELECT creation_tool_id FROM subagent_tasks WHERE id=@child)",
                ("child", visible.Id)))!;
            await f.Execute("UPDATE runs SET visible_through_sequence=@through WHERE id=@run", ("through", visibleThrough));
            Assert.Equal([visible.Id], (await f.List())!.Items.Select(item => item.Id));
            Assert.Equal("queued", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", hiddenByPrefix.Id)));
            await f.Execute("UPDATE runs SET visible_through_sequence=NULL,transcript_hidden_by=gen_random_uuid() WHERE id=@run");
            // Hidden whole: even a still-active child is not listed.
            Assert.Null(await f.List());
        });
    }

    [PostgreSqlFact]
    public async Task StatusChangesWithoutAChildRunWorkerNotifyTheParentStream()
    {
        await WithStore(async f =>
        {
            using var subscription = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, f.Parent.ConversationId)!;
            var child = await f.Create();
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            // The parent was cancelled: reconciliation cancels the queued child, which no worker ever claims.
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run");
            await f.Store.ReconcileAsync(f.Token);
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            Assert.Equal("cancelled", (await f.List())!.Items.Single().Status);

            // A queued child the user cancelled directly settles in reconciliation, which notifies its parent.
            var other = await NewParentWithQueuedChild(f);
            using var otherSubscription = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, other.Parent)!;
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@child", ("child", other.Child));
            await f.Store.ReconcileAsync(f.Token);
            Assert.True(otherSubscription.DurableStateChanges.TryRead(out _));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE id=@child AND settled_at IS NOT NULL", ("child", other.Child)));
        });
    }

    [PostgreSqlFact]
    public async Task CleanupFailureAndItsSettlementNotifyTheParentStream()
    {
        await WithStore(async f =>
        {
            var child = await f.Create();
            var clean = await f.Create();
            await f.Finish(child, "succeeded", "Report.");
            await f.Finish(clean, "succeeded", "Report.");
            using var subscription = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, f.Parent.ConversationId)!;
            // Recorded after the child's run worker last notified the parent: the list shows the failure at once.
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            Assert.Equal("failed", (await f.List())!.Items.Single(item => item.Id == child.Id).Status);
            // Confirmed settlement restores the run's outcome.
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            Assert.Equal("completed", (await f.List())!.Items.Single(item => item.Id == child.Id).Status);
            // Settlement without a recorded failure changes nothing listed and does not notify.
            await f.Store.SettleAsync(f.Parent.OwnerUserId, clean.Id, f.Token);
            Assert.False(subscription.DurableStateChanges.TryRead(out _));
        });
    }

    [PostgreSqlFact]
    public async Task LinksNeverReachAnotherParentsChildrenOrRows()
    {
        await WithStore(async f =>
        {
            var own = await f.Create();
            var other = await NewParentWithQueuedChild(f);
            var otherCreation = (Guid)(await f.Scalar("SELECT creation_tool_id FROM subagent_tasks WHERE id=@child", ("child", other.Child)))!;
            // A typed report header or a tool row ID of the owner's other conversation opens nothing here.
            Assert.Empty((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, other.Child, null, f.Token))!);
            Assert.Empty((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, null, otherCreation, f.Token))!);
            Assert.Equal(other.Child, Assert.Single((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, other.Parent, other.Child, null, f.Token))!).Id);
            Assert.Empty((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, other.Parent, own.Id, null, f.Token))!);
            // Each conversation's live list holds only its own children.
            Assert.Equal([own.Id], (await f.List())!.Items.Select(item => item.Id));
        });
    }

    // A second parent conversation of the fixture's agent, with one queued child.
    private static async Task<(Guid Parent, Guid Child)> NewParentWithQueuedChild(Fixture f)
    {
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        await f.Execute("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                SELECT @other,owner_user_id,agent_id,'Second parent',provider_id,selected_model FROM conversations WHERE id=@conversation;
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,provider_id,provider_name,provider_type,
                provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                SELECT @other_run,owner_user_id,@other,'running',clock_timestamp(),provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration FROM runs WHERE id=@run;
            """, ("other", conversation), ("other_run", run));
        var claim = f.Parent with { Id = run, ConversationId = conversation };
        using var result = System.Text.Json.JsonDocument.Parse(await f.Store.CreateAsync(claim, await f.Tool(claim),
            new("Second audit", "Inspect another boundary."), f.Token));
        return (conversation, result.RootElement.GetProperty("subagent_id").GetGuid());
    }

    private sealed partial class Fixture
    {
        internal async Task<SubagentStore.SubagentList?> List(Guid? owner = null)
        {
            await using var connection = await Open();
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, Token);
            var list = await SubagentStore.ReadListAsync(connection, transaction, owner ?? Parent.OwnerUserId, Parent.ConversationId, Token);
            await transaction.CommitAsync(Token);
            return list;
        }

        /// <summary>Another run of the parent conversation, copying the fixture parent run's provider. A continuation
        /// run is a wake's turn delivery, so it continues the current turn instead of starting one.</summary>
        internal async Task<Guid> ParentRun(string status, bool continuation = false)
        {
            var id = Guid.NewGuid();
            await Execute("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at,provider_id,provider_name,provider_type,
                    provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                SELECT @id,owner_user_id,conversation_id,@status,CASE WHEN @status='queued' THEN NULL ELSE clock_timestamp() END,
                    CASE WHEN @status IN ('queued','running') THEN NULL ELSE clock_timestamp() END,
                    provider_id,provider_name,provider_type,provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration
                FROM runs WHERE id=@run;
                """, ("id", id), ("status", status));
            if (continuation)
                await Execute("""
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,
                        delivered_at,delivery_kind,delivered_run_id)
                    VALUES(gen_random_uuid(),@owner,@conversation,'runtime',@id,'Continue.',clock_timestamp(),clock_timestamp(),'turn',@id);
                    """, ("id", id));
            return id;
        }
    }
}

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task TranscriptRowsLinkTheChildrenTheyReferToAtAnyStatus()
    {
        await WithStore(async f =>
        {
            var running = await f.Create();
            var creation = (Guid)(await f.Scalar("SELECT creation_tool_id FROM subagent_tasks WHERE id=@child", ("child", running.Id)))!;
            var finished = await f.Create();
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@child", ("child", running.Id));
            await f.Finish(finished, "succeeded", "Report.");
            await f.Store.SettleAsync(f.Parent.OwnerUserId, finished.Id, f.Token);

            var status = await f.ProviderTool(SubagentTools.StatusName);
            await f.Store.StatusAsync(f.Parent, status, finished.Id, f.Token);
            var listing = await f.ProviderTool(SubagentTools.StatusName);
            await f.Store.StatusAsync(f.Parent, listing, null, f.Token);
            var wait = await f.ProviderTool(SubagentTools.WaitName);
            await f.Store.WaitAsync(f.Parent, wait, f.Token);

            async Task<Guid[]> Linked(Guid? subagent = null, Guid? tool = null, Guid? owner = null) =>
                (await f.Store.ReadLinkedAsync(owner ?? f.Parent.OwnerUserId, f.Parent.ConversationId, subagent, tool, f.Token))!
                    .Select(item => item.Id).ToArray();
            Assert.Equal([running.Id], await Linked(tool: creation));
            Assert.Equal([finished.Id], await Linked(tool: status));
            Assert.Equal([finished.Id, running.Id], await Linked(tool: listing));
            Assert.Equal([running.Id], await Linked(tool: wait));
            var report = (await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, finished.Id, null, f.Token))!;
            Assert.Equal("completed", Assert.Single(report).Status);
            Assert.Equal(finished.Conversation, report[0].ConversationId);

            // A cancellation receipt names its child; rows that are no subagent control link nothing.
            var cancel = await f.ProviderTool(SubagentTools.CancelName);
            await f.Store.CancelAsync(f.Parent, cancel, running.Id, f.Token);
            Assert.Equal([running.Id], await Linked(tool: cancel));
            Assert.Empty(await Linked(tool: Guid.NewGuid()));
            Assert.Empty(await Linked(subagent: Guid.NewGuid()));

            // Owner scoping and the rewind mask.
            Assert.Null(await f.Store.ReadLinkedAsync(Guid.NewGuid(), f.Parent.ConversationId, finished.Id, null, f.Token));
            await f.Execute("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run");
            Assert.Empty(await Linked(subagent: finished.Id));
            Assert.Empty(await Linked(tool: creation));
            await Assert.ThrowsAsync<ArgumentException>(() => f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, null, null, f.Token));
        });
    }

    private sealed partial class Fixture
    {
        /// <summary>A running provider-issued tool row of the parent run, as the run loop records a subagent control.</summary>
        internal async Task<Guid> ProviderTool(string name)
        {
            var id = await Tool(Parent);
            await Execute("""
                UPDATE tool_executions SET provider_turn_id=gen_random_uuid(),provider_tool_name=@name,provider_arguments_json='{}',command=@name
                WHERE id=@tool;
                """, ("tool", id), ("name", name));
            return id;
        }
    }
}
