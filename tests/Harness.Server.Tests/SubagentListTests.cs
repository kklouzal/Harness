using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The parent conversation's live team list (SubagentStore.ReadListAsync), carried by its conversation-state snapshot:
// states, retirement times, the latest provider call's output rate, bounds, owner scoping, the rewind mask and parent
// notifications; and the members a transcript row links (ReadLinkedAsync).
public sealed partial class SubagentStoreTests
{
    private const string RateMetrics = "{\"outputTokens\":120,\"generationMilliseconds\":2000,\"derivedOutputTokensPerSecond\":60}";

    [PostgreSqlFact]
    public async Task ListReportsStatesRetirementOutputRateAndBoundedErrorsNewestFirst()
    {
        await WithStore(async f =>
        {
            Assert.Null(await f.List());
            var queued = await f.Create("Queued");
            var running = await f.Create("Running");
            var finished = await f.Create("Finished");
            var failed = await f.Create("Failed");
            await f.Execute("UPDATE runs SET status='running',started_at=clock_timestamp(),provider_metrics=@metrics::jsonb WHERE id=@child",
                ("child", running.Id), ("metrics", RateMetrics));
            await f.Complete(finished, "Done.");
            await f.Execute("UPDATE runs SET error=@error WHERE id=@child", ("child", failed.Id), ("error", new string('e', 1_000)));
            await f.Complete(failed, "Partial.", "failed");
            var waiting = await f.Create("Waiting");
            var asking = await f.Running(waiting);
            await f.Send(asking, "parent", "Which branch?");
            await f.Wait(asking);
            await f.Complete(waiting, "Asked the parent.");
            var (_, pending) = await f.CreateQueued("Pending");

            var list = (await f.List())!;
            Assert.False(list.Truncated);
            Assert.Equal([pending, waiting.Handle, failed.Handle, finished.Handle, running.Handle, queued.Handle],
                list.Items.Select(item => item.Handle));
            Assert.Equal(["queued", "waiting", "failed", "finished", "running", "queued"], list.Items.Select(item => item.Status));
            Assert.Equal(running.Conversation, list.Items[4].ConversationId);
            Assert.Equal(60d, list.Items[4].OutputTokensPerSecond);
            Assert.Null(list.Items[5].StartedAt);
            Assert.NotNull(list.Items[4].StartedAt);
            Assert.Null(list.Items[4].CompletedAt);
            Assert.NotNull(list.Items[3].CompletedAt);
            Assert.True(list.Items[2].Error!.Length <= SubagentStore.MaximumListedErrorCharacters);
            Assert.StartsWith("eee", list.Items[2].Error);
            Assert.Null(list.Items[3].Error);
            // Only an ended member has a retirement time: its last activity plus the inactivity setting.
            var retires = list.Items[3].RetiresAt!.Value;
            Assert.InRange(retires - DateTime.UtcNow, TimeSpan.FromMinutes(55), TimeSpan.FromMinutes(61));
            Assert.All(list.Items.Where(item => item.Status is "queued" or "running" or "waiting"), item => Assert.Null(item.RetiresAt));

            // Unconfirmed cleanup is a failure with its diagnostic, whatever the run's own outcome.
            await f.Execute("UPDATE subagent_tasks SET settled_at=NULL WHERE id=@child", ("child", finished.Id));
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, finished.Id, f.Token);
            var cleanup = (await f.List())!.Items.Single(item => item.Handle == finished.Handle);
            Assert.Equal("failed", cleanup.Status);
            Assert.Contains("quarantined", cleanup.Error);

            // Owner scoping: another owner sees nothing of this conversation.
            Assert.Null(await f.List(Guid.NewGuid()));
        });
    }

    [PostgreSqlFact]
    public async Task ListIsBoundedNewestFirstAndKeepsActiveMembersWhenTruncated()
    {
        await WithStore(async f =>
        {
            var active = await f.Create("Active");
            // Older-looking active member: it must survive truncation although newer members exist.
            await f.Execute("UPDATE team_members SET created_at=clock_timestamp()-interval '10 minutes' WHERE conversation_id=@child",
                ("child", active.Conversation));
            await f.Execute("UPDATE subagent_settings SET creations_per_run=128");
            try
            {
                for (var i = 0; i < SubagentStore.MaximumListed + 1; i++) await f.CreateQueued($"Queued {i}");
            }
            finally { await f.Execute("UPDATE subagent_settings SET creations_per_run=32"); }
            var list = (await f.List())!;
            Assert.True(list.Truncated);
            Assert.Equal(SubagentStore.MaximumListed, list.Items.Count);
            Assert.Equal(active.Handle, list.Items[^1].Handle);
            Assert.Equal(list.Items.OrderByDescending(item => item.CreatedAt).Select(item => item.Id), list.Items.Select(item => item.Id));
        });
    }

    [PostgreSqlFact]
    public async Task MembersCreatedInRewoundTurnsAreNeverListedAndRetireAtOnce()
    {
        await WithStore(async f =>
        {
            var visible = await f.Create("Visible");
            var hidden = await f.Create("Hidden");
            // A rewind to a tool-group boundary keeps only the prefix of the run: the later creation receipt is hidden.
            var visibleThrough = (int)(await f.Scalar("SELECT run_sequence FROM tool_executions WHERE id=(SELECT creation_tool_id FROM team_members WHERE conversation_id=@child)",
                ("child", visible.Conversation)))!;
            await f.Execute("UPDATE runs SET visible_through_sequence=@through WHERE id=@run", ("through", visibleThrough));
            Assert.Equal([visible.Handle], (await f.List())!.Items.Select(item => item.Handle));
            // The hidden member's activation is cancelled, then the member retires without waiting out its idle hour.
            await f.Store.ReconcileAsync(f.Token);
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@child", ("child", hidden.Id)));
            await f.Store.SettleAsync(f.Parent.OwnerUserId, hidden.Id, f.Token);
            await f.Store.ReconcileAsync(f.Token);
            Assert.NotEqual(DBNull.Value, await f.Scalar("SELECT retired_at FROM team_members WHERE conversation_id=@c", ("c", hidden.Conversation)));
            await f.Execute("UPDATE runs SET visible_through_sequence=NULL,transcript_hidden_by=gen_random_uuid() WHERE id=@run");
            // Hidden whole: even a still-active member is not listed.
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
            // The parent was cancelled: reconciliation cancels the queued activation, which no worker ever claims.
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run");
            await f.Store.ReconcileAsync(f.Token);
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            Assert.Equal("cancelled", (await f.List())!.Items.Single().Status);

            // A queued activation the user cancelled directly settles in reconciliation, which notifies its parent.
            var other = await NewParentWithQueuedChild(f);
            using var otherSubscription = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, other.Parent)!;
            await f.Execute("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@child", ("child", other.Child.Id));
            await f.Store.ReconcileAsync(f.Token);
            Assert.True(otherSubscription.DurableStateChanges.TryRead(out _));
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM subagent_tasks WHERE id=@child AND settled_at IS NOT NULL", ("child", other.Child.Id)));
        });
    }

    [PostgreSqlFact]
    public async Task CleanupFailureAndItsSettlementNotifyTheParentStream()
    {
        await WithStore(async f =>
        {
            var child = await f.Create("Child");
            var clean = await f.Create("Clean");
            await f.Finish(child, "succeeded", "Report.");
            await f.Finish(clean, "succeeded", "Report.");
            using var subscription = f.Broadcaster.Subscribe(f.Parent.OwnerUserId, f.Parent.ConversationId)!;
            // Recorded after the child's run worker last notified the parent: the list shows the failure at once.
            await f.Store.RecordCleanupFailureAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            Assert.Equal("failed", (await f.List())!.Items.Single(item => item.Handle == child.Handle).Status);
            // Confirmed settlement restores the run's outcome.
            await f.Store.SettleAsync(f.Parent.OwnerUserId, child.Id, f.Token);
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
            Assert.Equal("finished", (await f.List())!.Items.Single(item => item.Handle == child.Handle).Status);
            // Settlement without a recorded failure changes nothing listed and does not notify.
            await f.Store.SettleAsync(f.Parent.OwnerUserId, clean.Id, f.Token);
            Assert.False(subscription.DurableStateChanges.TryRead(out _));
        });
    }

    [PostgreSqlFact]
    public async Task LinksNeverReachAnotherParentsMembersOrRows()
    {
        await WithStore(async f =>
        {
            var own = await f.Create("Own work");
            var other = await NewParentWithQueuedChild(f);
            var otherMember = (Guid)(await f.Scalar("SELECT id FROM team_members WHERE conversation_id=@c", ("c", other.Child.Conversation)))!;
            var otherCreation = (Guid)(await f.Scalar("SELECT creation_tool_id FROM team_members WHERE id=@m", ("m", otherMember)))!;
            // A typed report header or a tool row ID of the owner's other conversation opens nothing here.
            Assert.Empty((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, otherMember.ToString(), null, f.Token))!);
            Assert.Empty((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, null, otherCreation, f.Token))!);
            Assert.Equal(otherMember, Assert.Single((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, other.Parent, other.Child.Handle, null, f.Token))!).Id);
            Assert.Empty((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, other.Parent, own.Handle, null, f.Token))!);
            // Each conversation's live list holds only its own members.
            Assert.Equal([own.Handle], (await f.List())!.Items.Select(item => item.Handle));
        });
    }

    // A second parent conversation of the fixture's agent, with one member and its first activation (queued).
    private static async Task<(Guid Parent, Child Child)> NewParentWithQueuedChild(Fixture f)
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
        var started = await SubagentTestSupport.CreateAndStartAsync(f.Store, f.Configuration, f.ConnectionString, claim, await f.Tool(claim),
            "Second audit", "Inspect another boundary.", f.Token);
        return (conversation, new(started.RunId, started.ConversationId, started.Handle));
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
    }
}

public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task TranscriptRowsLinkTheMembersTheyReferToAtAnyStateRetiredIncluded()
    {
        await WithStore(async f =>
        {
            var running = await f.Create("Running");
            var creation = (Guid)(await f.Scalar("SELECT creation_tool_id FROM team_members WHERE conversation_id=@c", ("c", running.Conversation)))!;
            var finished = await f.Create("Finished");
            await f.Running(running);
            await f.Complete(finished, "Report.");

            var status = await f.ProviderTool(SubagentTools.SubagentName);
            await f.Store.StatusAsync(f.Parent, status, [finished.Handle], f.Token);
            var listing = await f.ProviderTool(SubagentTools.SubagentName);
            await f.Store.StatusAsync(f.Parent, listing, null, f.Token);
            var send = await f.ProviderTool(SubagentTools.SubagentName);
            await f.Store.SendAsync(f.Parent, send, new(SubagentTools.Send, Handles: [running.Handle], Message: "Hurry."), f.Token);

            async Task<string[]> Linked(string? subagent = null, Guid? tool = null, Guid? owner = null) =>
                (await f.Store.ReadLinkedAsync(owner ?? f.Parent.OwnerUserId, f.Parent.ConversationId, subagent, tool, f.Token))!
                    .Select(item => item.Handle).ToArray();
            Assert.Equal([running.Handle], await Linked(tool: creation));
            Assert.Equal([finished.Handle], await Linked(tool: status));
            Assert.Equal([finished.Handle, running.Handle], await Linked(tool: listing));
            Assert.Equal([running.Handle], await Linked(tool: send));
            var report = (await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, finished.Handle, null, f.Token))!;
            Assert.Equal("finished", Assert.Single(report).Status);
            Assert.Equal(finished.Conversation, report[0].ConversationId);
            Assert.Equal([finished.Handle], await Linked(subagent: report[0].Id.ToString()));

            // A retired member's transcript stays reachable from its links.
            var retire = await f.ProviderTool(SubagentTools.SubagentName);
            await f.Store.RetireAsync(f.Parent, retire, [finished.Handle], f.Token);
            Assert.Equal("retired", Assert.Single((await f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId,
                finished.Handle, null, f.Token))!).Status);
            Assert.Equal([finished.Handle], await Linked(tool: retire));
            Assert.Empty(await Linked(tool: Guid.NewGuid()));
            Assert.Empty(await Linked(subagent: Guid.NewGuid().ToString()));
            // A wait links the members it named (its of).
            var wait = await f.ProviderTool(SubagentTools.SubagentName);
            await f.Store.WaitAsync(f.Parent, wait, new(SubagentTools.Wait, Handles: [running.Handle], WaitForAll: true), f.Token);
            Assert.Equal([running.Handle], await Linked(tool: wait));

            // Owner scoping and the rewind mask.
            Assert.Null(await f.Store.ReadLinkedAsync(Guid.NewGuid(), f.Parent.ConversationId, finished.Handle, null, f.Token));
            await f.Execute("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run");
            Assert.Empty(await Linked(subagent: finished.Handle));
            Assert.Empty(await Linked(tool: creation));
            await Assert.ThrowsAsync<ArgumentException>(() => f.Store.ReadLinkedAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, null, null, f.Token));
        });
    }

    private sealed partial class Fixture
    {
        /// <summary>A running provider-issued tool row of the parent run, as the run loop records a subagent control.</summary>
        internal async Task<Guid> ProviderTool(string name)
        {
            var id = await Tool(Parent, name);
            await Execute("""
                UPDATE tool_executions SET provider_turn_id=gen_random_uuid(),provider_tool_name=@name,provider_arguments_json='{}' WHERE id=@tool;
                """, ("tool", id), ("name", name));
            return id;
        }
    }
}
