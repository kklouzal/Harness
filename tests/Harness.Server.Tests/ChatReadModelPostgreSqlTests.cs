using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

public sealed class ChatReadModelPostgreSqlTests
{
    // Whichever writer commits it, a created, relisted or deleted conversation reaches the owner's notification stream
    // as conversations-changed (the row trigger and ConversationDirectoryListener); nothing else does.
    [PostgreSqlFact]
    public async Task CommittedConversationListChangesReachTheOwnersNotificationStream()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"directory-{Guid.NewGuid():N}", "Directory Owner"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var broadcaster = factory.Services.GetRequiredService<UserNotificationBroadcaster>();
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            using var listener = new ConversationDirectoryListener(PostgresTestSupport.Configuration(cs, "unused", "unused"),
                readiness, broadcaster, NullLogger<ConversationDirectoryListener>.Instance);
            using var response = await client.GetAsync("/api/notifications/events/v2", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var reader = new StreamReader(body);
            async Task<JsonElement> NextAsync() => (await SseFrames.NextAsync(reader, "conversations-changed", deadline.Token)).Data;
            static void AssertChange(JsonElement change, string kind, Guid agent, Guid conversation)
            {
                Assert.Equal(kind, change.GetProperty("change").GetString());
                Assert.Equal(agent, change.GetProperty("agentId").GetGuid());
                Assert.Equal(conversation, change.GetProperty("conversationId").GetGuid());
                // Identifiers only.
                Assert.Equal(3, change.EnumerateObject().Count());
            }

            // A page that was open before the listener's connection listened may have missed changes: it rereads.
            await listener.StartAsync(deadline.Token);
            try
            {
                await listener.Listening.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
                var resync = await NextAsync();
                Assert.Equal("resync", resync.GetProperty("change").GetString());
                Assert.Single(resync.EnumerateObject());

                var conversation = await PostgresTestSupport.CreateConversation(client);
                AssertChange(await NextAsync(), "created", conversation.AgentId, conversation.Id);
                // A turn started by any writer (plain SQL here, as the queue's promotion trigger writes it) dates the
                // conversation for every open page: the conversation and the run's start, nothing else.
                var run = Guid.NewGuid();
                await ExecuteAsync(cs, "INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued')",
                    ("run", run), ("owner", owner.Id), ("conversation", conversation.Id));
                var activity = await NextAsync();
                Assert.Equal("activity", activity.GetProperty("change").GetString());
                Assert.Equal(conversation.Id, activity.GetProperty("conversationId").GetGuid());
                Assert.Equal(await ScalarAsync<DateTime>(cs, "SELECT created_at FROM runs WHERE id=@run", ("run", run)),
                    activity.GetProperty("at").GetDateTimeOffset().UtcDateTime);
                Assert.Equal(3, activity.EnumerateObject().Count());
                await ExecuteAsync(cs, "DELETE FROM runs WHERE id=@run", ("run", run));
                using (var renamed = await client.PutAsJsonAsync($"/api/conversations/{conversation.Id}", new { title = "Renamed" }, deadline.Token))
                    Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
                AssertChange(await NextAsync(), "changed", conversation.AgentId, conversation.Id);

                // Not announced: a write that leaves the listed fields as they were, and a change that is rolled back.
                // The next event is the model change after them.
                await ExecuteAsync(cs, "UPDATE conversations SET title=title, goal_evidence_fence=clock_timestamp() WHERE id=@id", ("id", conversation.Id));
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync(deadline.Token);
                    await using var transaction = await connection.BeginTransactionAsync(deadline.Token);
                    await using var command = new NpgsqlCommand("UPDATE conversations SET title='Never committed' WHERE id=@id", connection, transaction);
                    command.Parameters.AddWithValue("id", conversation.Id);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(deadline.Token));
                    await transaction.RollbackAsync(deadline.Token);
                }
                // A writer the web knows nothing about (a channel's /model, a provider retirement): plain SQL here.
                await ExecuteAsync(cs, "UPDATE conversations SET selected_model='another-model', reasoning_effort=NULL WHERE id=@id", ("id", conversation.Id));
                AssertChange(await NextAsync(), "changed", conversation.AgentId, conversation.Id);
                await ExecuteAsync(cs, "DELETE FROM conversations WHERE id=@id", ("id", conversation.Id));
                AssertChange(await NextAsync(), "deleted", conversation.AgentId, conversation.Id);
            }
            finally { await listener.StopAsync(CancellationToken.None); }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // Every distinct dropped chatter change is sent again once: a later change can name an older item (a score, a carried
    // state), so the first dropped one of a conversation alone would not let the client reread it.
    [Fact]
    public void DroppedChatterChangesAreSentAgainOnceEach()
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var owner = Guid.NewGuid();
        using var subscription = Assert.IsType<UserNotificationBroadcaster.Subscription>(broadcaster.Subscribe(owner));
        Assert.Empty(subscription.ConsumeDroppedChatter());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var olderItem = Guid.NewGuid();
        var firstEvents = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        broadcaster.NotifyChannelChatter(owner, first, firstEvents[0]);
        broadcaster.NotifyChannelChatter(owner, first, firstEvents[0]);
        foreach (var id in firstEvents.Skip(1)) broadcaster.NotifyChannelChatter(owner, first, id);
        broadcaster.NotifyChannelChatter(owner, first, olderItem);
        for (var index = 0; index < 64; index++) broadcaster.NotifyChannelChatter(owner, second, Guid.NewGuid());
        // 72 changes into 64 places: the 8 oldest, all of the first conversation, were dropped; the repeated one is kept once.
        var recovered = subscription.ConsumeDroppedChatter();
        Assert.Equal([.. firstEvents.Append(olderItem).Select(id => new ChannelChatterChange(first, id)).OrderBy(change => change.EventId)],
            recovered.OrderBy(change => change.EventId));
        Assert.Empty(subscription.ConsumeDroppedChatter());
        // At most MaxDroppedChatter changes wait at once.
        for (var index = 0; index < 64 + UserNotificationBroadcaster.Subscription.MaxDroppedChatter + 5; index++)
            broadcaster.NotifyChannelChatter(owner, Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(UserNotificationBroadcaster.Subscription.MaxDroppedChatter, subscription.ConsumeDroppedChatter().Count);
    }

    // A change dropped from a full subscription is recovered as one resync, never lost.
    [Fact]
    public void ADroppedConversationListChangeBecomesOneResync()
    {
        using var broadcaster = new UserNotificationBroadcaster();
        var owner = Guid.NewGuid();
        using var subscription = Assert.IsType<UserNotificationBroadcaster.Subscription>(broadcaster.Subscribe(owner));
        Assert.False(subscription.ConsumeDroppedConversations());
        for (var index = 0; index < 65; index++)
            broadcaster.NotifyConversationChanged(owner, new(Guid.NewGuid(), Guid.NewGuid(), "changed"));
        Assert.True(subscription.ConsumeDroppedConversations());
        Assert.False(subscription.ConsumeDroppedConversations());
        // Another owner's changes are not this subscription's.
        broadcaster.NotifyConversationChanged(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), "created"));
        var read = 0;
        while (subscription.Reader.TryRead(out var item))
        {
            Assert.Equal("changed", item.Conversation?.Change);
            read++;
        }
        Assert.Equal(64, read);
    }

    // The run read model marks a turn Harness started itself (request ID wake:…) in every reader the web uses, so the
    // web can tell Harness's own turn-opening message from one a person typed with the same words.
    [PostgreSqlFact]
    public async Task EveryRunReaderMarksAWakeTurnAndNoOther()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"wake-marker-{Guid.NewGuid():N}", "Wake Marker"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            // A person's turn that merely opens with a wake header.
            using var typed = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "[Timer elapsed]\nI typed this myself.", requestId = "typed-turn" }, deadline.Token);
            Assert.Equal(HttpStatusCode.Accepted, typed.StatusCode);
            using var admitted = JsonDocument.Parse(await typed.Content.ReadAsStringAsync(deadline.Token));
            var typedRun = admitted.RootElement.GetProperty("run").GetProperty("id").GetGuid();
            Assert.False(admitted.RootElement.GetProperty("run").TryGetProperty("wake", out _));
            await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', started_at=clock_timestamp(), completed_at=clock_timestamp() WHERE id=@id", ("id", typedRun));
            // The turn a wake delivery queues (ConversationWakes: request ID wake:<id>).
            var wakeRun = Guid.NewGuid();
            await ExecuteAsync(cs, """
                INSERT INTO runs(id, owner_user_id, conversation_id, request_id, status) VALUES(@run, @owner, @conversation, @request, 'queued');
                INSERT INTO messages(id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES(gen_random_uuid(), @owner, @conversation, @run, 0, 'user', '[Timer elapsed]');
                """, ("run", wakeRun), ("owner", owner.Id), ("conversation", conversation.Id), ("request", $"wake:{Guid.NewGuid():N}"));

            static void AssertMarks(JsonElement runs, Guid wake, Guid typed)
            {
                var byId = runs.EnumerateArray().ToDictionary(run => run.GetProperty("id").GetGuid());
                Assert.True(byId[wake].GetProperty("wake").GetBoolean());
                Assert.False(byId[typed].TryGetProperty("wake", out _));
            }
            using (var listed = JsonDocument.Parse(await client.GetStringAsync($"/api/conversations/{conversation.Id}/runs", deadline.Token)))
                AssertMarks(listed.RootElement, wakeRun, typedRun);
            using (var single = JsonDocument.Parse(await client.GetStringAsync($"/api/runs/{wakeRun}", deadline.Token)))
                Assert.True(single.RootElement.GetProperty("wake").GetBoolean());
            using (var single = JsonDocument.Parse(await client.GetStringAsync($"/api/runs/{typedRun}", deadline.Token)))
                Assert.False(single.RootElement.TryGetProperty("wake", out _));
            using (var stream = await client.GetAsync($"/api/conversations/{conversation.Id}/events", HttpCompletionOption.ResponseHeadersRead, deadline.Token))
            {
                stream.EnsureSuccessStatusCode();
                await using var body = await stream.Content.ReadAsStreamAsync(deadline.Token);
                using var reader = new StreamReader(body);
                AssertMarks((await SseFrames.NextAsync(reader, "conversation-state", deadline.Token)).Data.GetProperty("runs"), wakeRun, typedRun);
            }
            // Stop answers with the run as the lists show it.
            using var cancelled = await client.PostAsync($"/api/runs/{wakeRun}/cancel", null, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
            using var cancelledRun = JsonDocument.Parse(await cancelled.Content.ReadAsStringAsync(deadline.Token));
            Assert.Equal("cancelled", cancelledRun.RootElement.GetProperty("status").GetString());
            Assert.True(cancelledRun.RootElement.GetProperty("wake").GetBoolean());
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
