using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Settled multi-user Cloak messages and the chatter view (GET /api/conversations/{id}/channel-chatter).
public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelChatterPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task SettledMessagesListTheirDecisionsAndActualScoresNewestFirst()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-chatter-{Guid.NewGuid():N}", "Channel chatter"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var other = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    channelMode: "voice", requireAgentName: true, multiUser: true);
                var (called, mentioned, pending) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                var absent = Guid.Parse("00000000-0000-0000-0000-000000000001");
                var modeled = Guid.Parse("00000000-0000-0000-0000-000000000002");
                var weights = new string('a', 64);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                                native_conversation_id, native_user_id, native_user_display_name, native_message_id, content, status,
                                disposition, disposition_detail, channel_mode, binding_id, conversation_id, occurred_at)
                            VALUES
                            (@called, @owner, @account, 'v1', 'message', 'group', 'server', 'channel', 'sam', 'Sam', 'v1',
                                'Runner, what time is it?', 'admitted', 'turn_admitted', NULL, 'voice', @binding, @other, now() - interval '30 seconds'),
                            (@mentioned, @owner, @account, 'v2', 'message', 'group', 'server', 'channel', 'allowed', 'Kyle K', 'v2',
                                'tell Runner I said hi', 'ignored', 'agent_name_not_present', 'name_mentioned', 'voice', @binding, NULL, now() - interval '20 seconds'),
                            (@absent, @owner, @account, 'v3', 'message', 'group', 'server', 'channel', 'allowed', NULL, 'v3',
                                'lol', 'ignored', 'agent_name_not_present', NULL, 'voice', @binding, NULL, now() - interval '10 seconds'),
                            (@pending, @owner, @account, 'v4', 'message', 'group', 'server', 'channel', 'allowed', NULL, 'v4',
                                'still deciding', 'processing', NULL, NULL, 'voice', @binding, NULL, now()),
                            (@modeled, @owner, @account, 'v5', 'message', 'group', 'server', 'channel', 'allowed', NULL, 'v5',
                                'Noon, then?', 'admitted', 'turn_admitted', 'model', 'voice', @binding, @conversation, now() - interval '10 seconds');
                        INSERT INTO channel_chatter_history (event_id, owner_user_id, conversation_id, live_reason)
                           VALUES (@called, @owner, @conversation, 'call');
                        INSERT INTO channel_sidechat_scores (event_id, owner_user_id, turn_revision, source_mutation_revision,
                            model_revision, decision, admits, score, inference_ms, responded, disposition_detail)
                           VALUES (@modeled, @owner, 0, 0, @weights, 'scored', TRUE, 0.81, 3.2, TRUE, 'model');
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", accountId);
                    seed.Parameters.AddWithValue("binding", bindingId);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    seed.Parameters.AddWithValue("other", other.Id);
                    seed.Parameters.AddWithValue("called", called);
                    seed.Parameters.AddWithValue("mentioned", mentioned);
                    seed.Parameters.AddWithValue("absent", absent);
                    seed.Parameters.AddWithValue("pending", pending);
                    seed.Parameters.AddWithValue("modeled", modeled);
                    seed.Parameters.AddWithValue("weights", weights);
                    await seed.ExecuteNonQueryAsync();
                }

                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                var items = root.GetProperty("items").EnumerateArray().ToArray();
                // Decided messages only (not the one still processing), newest first.
                Assert.Equal([modeled, absent, mentioned, called], items.Select(item => item.GetProperty("eventId").GetGuid()));
                Assert.False(root.GetProperty("hasMoreBefore").GetBoolean());
                Assert.Equal(["Allowed", "Allowed", "Kyle K", "Sam"], items.Select(item => item.GetProperty("speaker").GetString()));
                Assert.Equal(["admitted", "dormant", "dormant", "admitted"], items.Select(item => item.GetProperty("state").GetString()));
                Assert.Equal("lol", items[1].GetProperty("text").GetString());
                var decisions = items.Select(item => item.GetProperty("decision")).ToArray();
                Assert.Equal([("respond", "model"), ("ignore", "none"), ("ignore", "mention"), ("respond", "call")],
                    decisions.Select(d => (d.GetProperty("live").GetString(), d.GetProperty("reason").GetString())));
                var score = items[0].GetProperty("score");
                Assert.Equal(weights, score.GetProperty("modelRevision").GetString());
                Assert.Equal("scored", score.GetProperty("outcome").GetString());
                Assert.Equal(0.81, score.GetProperty("probability").GetDouble());
                Assert.Equal(3.2, score.GetProperty("inferenceMs").GetDouble());
                Assert.All(items.Skip(1), item => Assert.Equal(JsonValueKind.Null, item.GetProperty("score").ValueKind));

                // Paging: the newest one item, then older ones before it (exclusive bounds, an event id to break ties).
                using var first = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter?limit=1");
                var page = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
                Assert.True(page.GetProperty("hasMoreBefore").GetBoolean());
                var newest = page.GetProperty("items")[0];
                var before = Uri.EscapeDataString(newest.GetProperty("occurredAt").GetString()!);
                using var older = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/channel-chatter?before={before}&beforeEventId={newest.GetProperty("eventId").GetGuid()}");
                Assert.Equal([absent, mentioned, called], JsonDocument.Parse(await older.Content.ReadAsStringAsync()).RootElement
                    .GetProperty("items").EnumerateArray().Select(item => item.GetProperty("eventId").GetGuid()));
                using var bad = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter?limit=501");
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

                // Only a multi-user Cloak conversation has chatter, and the conversation list says which.
                using var none = await client.GetAsync($"/api/conversations/{other.Id}/channel-chatter");
                Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
                async Task<bool> ListedChatter(Guid agentId, Guid conversationId)
                {
                    using var list = await client.GetAsync($"/api/agents/{agentId}/conversations");
                    return JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement.EnumerateArray()
                        .Single(item => item.GetProperty("id").GetGuid() == conversationId).GetProperty("channelChatter").GetBoolean();
                }
                Assert.True(await ListedChatter(conversation.AgentId, conversation.Id));
                Assert.False(await ListedChatter(other.AgentId, other.Id));

                // Pruning the payload removes the visible sender and text while keeping the receipt.
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var age = new NpgsqlCommand(
                        "UPDATE channel_inbound_events SET created_at = created_at - interval '400 days', updated_at = now() WHERE owner_user_id=@owner",
                        connection);
                    age.Parameters.AddWithValue("owner", owner.Id);
                    await age.ExecuteNonQueryAsync();
                }
                await new StorageGovernanceStore(connectionString, TestWorkspaces.Create(Path.GetTempPath()).AgentRoots(), TimeProvider.System)
                    .PruneDuplicateChannelPayloadsAsync();
                using var pruned = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter");
                var prunedItems = JsonDocument.Parse(await pruned.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(JsonValueKind.Null, prunedItems[2].GetProperty("text").ValueKind);
                Assert.Equal(JsonValueKind.Null, prunedItems[2].GetProperty("score").ValueKind);
                Assert.Equal("Allowed", prunedItems[2].GetProperty("speaker").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task UnstampedForumChatterUsesOnlyItsExactOwnedPost()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-chatter-forum-{Guid.NewGuid():N}", "Forum chatter"));
            var outsider = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-chatter-outsider-{Guid.NewGuid():N}", "Chatter outsider"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var template = await PostgresTestSupport.CreateConversation(client);
                var first = await PostgresTestSupport.CreateConversation(client);
                var second = await PostgresTestSupport.CreateConversation(client);
                var (account, binding, exact, unrelated) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(cs, owner.Id, account, binding, template.AgentId, template.Id,
                    routingMode: "subconversation", requireAgentName: true, multiUser: true);
                await using (var db = new NpgsqlConnection(cs))
                {
                    await db.OpenAsync();
                    await using var setup = new NpgsqlCommand("""
                        INSERT INTO channel_native_child_facts (owner_user_id, binding_id, native_subconversation_id,
                                native_available, native_observed_at)
                            VALUES (@owner, @binding, 'post-first', TRUE, clock_timestamp()),
                                   (@owner, @binding, 'post-second', TRUE, clock_timestamp());
                        INSERT INTO channel_binding_subconversations (id, owner_user_id, binding_id, agent_id, native_subconversation_id, conversation_id)
                            VALUES (gen_random_uuid(), @owner, @binding, @first_agent, 'post-first', @first),
                                   (gen_random_uuid(), @owner, @binding, @second_agent, 'post-second', @second);
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind,
                                native_scope_id, native_conversation_id, native_thread_id, native_user_id, native_message_id, content,
                                status, disposition, binding_id, occurred_at)
                            VALUES (@exact, @owner, @account, 'exact', 'message', 'group', 'server', 'channel', 'post-first', 'allowed',
                                'exact', 'In the first post', 'ignored', 'agent_name_not_present', @binding, now() - interval '1 minute'),
                                   (@unrelated, @owner, @account, 'unrelated', 'message', 'group', 'other-server', 'channel', 'post-first', 'allowed',
                                'unrelated', 'In a different server', 'ignored', 'agent_name_not_present', @binding, now());
                        """, db);
                    setup.Parameters.AddWithValue("owner", owner.Id);
                    setup.Parameters.AddWithValue("account", account);
                    setup.Parameters.AddWithValue("binding", binding);
                    setup.Parameters.AddWithValue("first", first.Id);
                    setup.Parameters.AddWithValue("second", second.Id);
                    setup.Parameters.AddWithValue("first_agent", first.AgentId);
                    setup.Parameters.AddWithValue("second_agent", second.AgentId);
                    setup.Parameters.AddWithValue("exact", exact);
                    setup.Parameters.AddWithValue("unrelated", unrelated);
                    await setup.ExecuteNonQueryAsync();
                }

                async Task<Guid[]> EventsAsync(Guid conversation)
                {
                    // The newer wrong-scope candidate must not displace the owned post on a one-row page.
                    using var response = await client.GetAsync($"/api/conversations/{conversation}/channel-chatter?limit=1");
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    Assert.False(document.RootElement.GetProperty("hasMoreBefore").GetBoolean());
                    return document.RootElement.GetProperty("items").EnumerateArray()
                        .Select(item => item.GetProperty("eventId").GetGuid()).ToArray();
                }
                Assert.Equal([exact], await EventsAsync(first.Id));
                Assert.Empty(await EventsAsync(second.Id));
                Assert.Empty(await EventsAsync(template.Id));
                await using var outsiderFactory = new DatabaseApplicationFactory(cs, outsider);
                using var outsiderClient = outsiderFactory.CreateClient();
                using var notFound = await outsiderClient.GetAsync($"/api/conversations/{first.Id}/channel-chatter");
                Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id, outsider.Id); }
        }

        [PostgreSqlFact]
        public async Task MutationsInvalidateChatterAndItsReleasedContext()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-chatter-mutations-{Guid.NewGuid():N}", "Channel chatter mutations"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    requireAgentName: true, multiUser: true);
                await ExecuteAsync(connectionString, "UPDATE agents SET name='Nova' WHERE id=@id", conversation.AgentId);
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var mutations = factory.Services.GetRequiredService<ChannelMessageMutationService>();
                var chatter = factory.Services.GetRequiredService<ChannelChatterNotifier>();
                var worker = CreateInboxWorker(factory, inbox);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                async Task<ChannelInboundReceipt> ProcessNextAsync()
                {
                    var receipt = Require(await inbox.ClaimAsync(CancellationToken.None));
                    await worker.ProcessAsync(receipt, CancellationToken.None);
                    return receipt;
                }
                async Task<ChannelInboundReceipt> SendAsync(string id, string text)
                {
                    await inbox.ReceiveAsync(account, Envelope(id, "allowed", text), CancellationToken.None);
                    return await ProcessNextAsync();
                }
                Task EditAsync(string id, string text) => mutations.ReceiveAsync(account,
                    new($"edit:{id}:{Guid.NewGuid():N}", "edit", id, "server", "channel", text, []), CancellationToken.None);
                Task DeleteAsync(string id) => mutations.ReceiveAsync(account,
                    new($"delete:{id}", "delete", id, "server", "channel", null, []), CancellationToken.None);
                async Task<JsonElement[]> ItemsAsync()
                {
                    using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter");
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    return document.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray();
                }
                using var subscription = factory.Services.GetRequiredService<UserNotificationBroadcaster>().Subscribe(owner.Id)!;
                List<(Guid Conversation, Guid Event)> Announced()
                {
                    var changes = new List<(Guid, Guid)>();
                    while (subscription.Reader.TryRead(out var item))
                        if (item.Chatter is { } change) changes.Add((change.ConversationId, change.EventId));
                    return changes;
                }

                var old = await SendAsync("old", "meet at 5");
                var gone = await SendAsync("gone", "remove this utterance");
                var addressed = await SendAsync("addressed", "Nova, what time is it?");
                Assert.Equal("admitted", await ScalarAsync<string>(connectionString, "SELECT status FROM channel_inbound_events WHERE id=@id", addressed.Id));
                Assert.Equal("carried", (await ItemsAsync()).Single(item => item.GetProperty("eventId").GetGuid() == old.Id)
                    .GetProperty("state").GetString());
                Announced();

                await DeleteAsync("gone");
                Assert.Equal([(conversation.Id, gone.Id)], Announced());
                Assert.Equal(JsonValueKind.Null, (await ItemsAsync()).Single(item => item.GetProperty("eventId").GetGuid() == gone.Id)
                    .GetProperty("text").ValueKind);

                await EditAsync("addressed", "Nova, what day is it?");
                Assert.Contains((conversation.Id, addressed.Id), Announced());
                var amended = (await ItemsAsync()).Single(item => item.GetProperty("eventId").GetGuid() == addressed.Id);
                Assert.Equal("Nova, what day is it?", amended.GetProperty("text").GetString());
                Assert.Equal(JsonValueKind.Null, amended.GetProperty("score").ValueKind);

                await DeleteAsync("addressed");
                var released = Announced();
                Assert.Contains((conversation.Id, addressed.Id), released);
                Assert.Contains((conversation.Id, old.Id), released);
                var afterDelete = await ItemsAsync();
                Assert.Equal("[Deleted channel message.]", afterDelete.Single(item => item.GetProperty("eventId").GetGuid() == addressed.Id)
                    .GetProperty("text").GetString());
                Assert.Equal("dormant", afterDelete.Single(item => item.GetProperty("eventId").GetGuid() == old.Id)
                    .GetProperty("state").GetString());

                // Even an old row disappears while the inbox is deciding its edit and reappears at the original time.
                await ExecuteAsync(connectionString, """
                    UPDATE channel_inbound_events SET created_at=created_at - interval '2 days', occurred_at=occurred_at - interval '2 days'
                    WHERE id=@id
                    """, old.Id);
                await EditAsync("old", "meet at 6");
                Assert.Equal([(conversation.Id, old.Id)], Announced());
                Assert.DoesNotContain(await ItemsAsync(), item => item.GetProperty("eventId").GetGuid() == old.Id);
                Assert.Equal(old.Id, (await ProcessNextAsync()).Id);
                Assert.Equal("ignored/agent_name_not_present", await ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", old.Id));
                var redecided = (await ItemsAsync()).Single(item => item.GetProperty("eventId").GetGuid() == old.Id);
                Assert.Equal("meet at 6", redecided.GetProperty("text").GetString());
                Assert.True(redecided.GetProperty("occurredAt").GetDateTime() < DateTime.UtcNow.AddDays(-1));
                Assert.Equal(JsonValueKind.Null, redecided.GetProperty("score").ValueKind);
                await chatter.AnnounceAsync(owner.Id, old.Id, CancellationToken.None);
                Assert.Contains((conversation.Id, old.Id), Announced());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task EditingAnArchivedReceiptAfterRotationInvalidatesTheOldPage()
        {
            var token = TestContext.Current.CancellationToken;
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"channel-chatter-rotation-{Guid.NewGuid():N}", "Chatter rotation"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var original = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId, current) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(cs, owner.Id, accountId, bindingId, original.AgentId, original.Id,
                    requireAgentName: true, multiUser: true);
                var account = new ChannelAccountContext(accountId, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var worker = CreateInboxWorker(factory, inbox);
                await inbox.ReceiveAsync(account, Envelope("archived", "allowed", "The first version"), token);
                var eventId = Require(await inbox.ClaimAsync(token));
                await worker.ProcessAsync(eventId, token);

                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync(token);
                    await using var rotate = new NpgsqlCommand("""
                        INSERT INTO channel_chatter_history (event_id, owner_user_id, conversation_id, live_reason)
                        VALUES (@event, @owner, @original, 'none');
                        INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@current, @owner, @agent, 'New channel turn');
                        UPDATE channel_bindings SET conversation_id=@current, revision=revision+1, updated_at=clock_timestamp()
                        WHERE id=@binding AND owner_user_id=@owner;
                        """, connection);
                    rotate.Parameters.AddWithValue("event", eventId.Id);
                    rotate.Parameters.AddWithValue("owner", owner.Id);
                    rotate.Parameters.AddWithValue("original", original.Id);
                    rotate.Parameters.AddWithValue("current", current);
                    rotate.Parameters.AddWithValue("agent", original.AgentId);
                    rotate.Parameters.AddWithValue("binding", bindingId);
                    await rotate.ExecuteNonQueryAsync(token);
                }

                async Task<string?[]> TextsAsync(Guid conversation)
                {
                    using var response = await client.GetAsync($"/api/conversations/{conversation}/channel-chatter", token);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    return document.RootElement.GetProperty("items").EnumerateArray()
                        .Select(item => item.GetProperty("text").GetString()).ToArray();
                }
                Assert.Equal(["The first version"], await TextsAsync(original.Id));
                Assert.Empty(await TextsAsync(current));

                using var subscription = factory.Services.GetRequiredService<UserNotificationBroadcaster>().Subscribe(owner.Id)!;
                await factory.Services.GetRequiredService<ChannelMessageMutationService>().ReceiveAsync(account,
                    new("edit:archived", "edit", "archived", "server", "channel", "The edited version", []), token);
                var changes = new List<ChannelChatterChange>();
                while (subscription.Reader.TryRead(out var notification))
                    if (notification.Chatter is { } changed) changes.Add(changed);
                Assert.Contains(new ChannelChatterChange(original.Id, eventId.Id), changes);
                Assert.Empty(await TextsAsync(original.Id));
                Assert.Empty(await TextsAsync(current));

                await worker.ProcessAsync(Require(await inbox.ClaimAsync(token)), token);
                Assert.Empty(await TextsAsync(original.Id));
                Assert.Equal(["The edited version"], await TextsAsync(current));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        // A deleted message is no activity: the roster leaves out a writer whose only lines of the week were deleted.
        [PostgreSqlFact]
        public async Task TheRosterCountsNoDeletedMessage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channel-chatter-roster-{Guid.NewGuid():N}", "Channel chatter roster"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var (accountId, bindingId) = (Guid.NewGuid(), Guid.NewGuid());
                await InsertRoutingAsync(connectionString, owner.Id, accountId, bindingId, conversation.AgentId, conversation.Id,
                    requireAgentName: true, multiUser: true);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    // Sam's message erased (unaddressed), Kim's replaced by the deletion marker (admitted), Lee's kept.
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                                native_conversation_id, native_user_id, native_user_display_name, native_message_id, content, status,
                                disposition, channel_mode, binding_id, conversation_id, occurred_at)
                            VALUES
                            (gen_random_uuid(), @owner, @account, 't1', 'message', 'group', 'server', 'channel', 'sam', 'Sam', 't1',
                                NULL, 'ignored', 'message_deleted', 'text', @binding, @conversation, now() - interval '3 minutes'),
                            (gen_random_uuid(), @owner, @account, 't2', 'message', 'group', 'server', 'channel', 'kim', 'Kim', 't2',
                                '[Deleted channel message.]', 'admitted', 'message_deleted', 'text', @binding, @conversation, now() - interval '2 minutes'),
                            (gen_random_uuid(), @owner, @account, 't3', 'message', 'group', 'server', 'channel', 'lee', 'Lee', 't3',
                                'hi all', 'ignored', 'agent_name_not_present', 'text', @binding, @conversation, now() - interval '1 minute');
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", accountId);
                    seed.Parameters.AddWithValue("binding", bindingId);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    await seed.ExecuteNonQueryAsync();
                }
                await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner.Id, CancellationToken.None);
                var (source, crowd) = await factory.Services.GetRequiredService<ChannelReplyRoster>().ReadCrowdAsync(ownerDb.Connection,
                    owner.Id, bindingId, new("text", "Runner", conversation.Id, null), "allowed", DateTime.UtcNow, CancellationToken.None);
                Assert.Equal(ChannelReplyRosterSource.Activity, source);
                Assert.Equal(1, crowd.Speakers);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
