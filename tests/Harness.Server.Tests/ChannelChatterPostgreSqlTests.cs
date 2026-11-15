using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Shadow scoring of a multi-user Cloak binding's messages and the chatter view (GET /api/conversations/{id}/channel-chatter).
public sealed partial class ChannelTransportPostgreSqlTests
{
    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelChatterPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task EveryDecidedMessageIsScoredAndListedNewestFirstForTheOwner()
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
                var (called, mentioned, absent, pending) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_scope_id,
                                native_conversation_id, native_user_id, native_user_display_name, native_message_id, content, status,
                                disposition, disposition_detail, channel_mode, binding_id, conversation_id, occurred_at)
                            VALUES
                            (@called, @owner, @account, 'v1', 'message', 'group', 'server', 'channel', 'sam', 'Sam', 'v1',
                                'Runner, what time is it?', 'admitted', 'turn_admitted', NULL, 'voice', @binding, @conversation, now() - interval '30 seconds'),
                            (@mentioned, @owner, @account, 'v2', 'message', 'group', 'server', 'channel', 'allowed', 'Kyle K', 'v2',
                                'tell Runner I said hi', 'ignored', 'agent_name_not_present', 'name_mentioned', 'voice', @binding, NULL, now() - interval '20 seconds'),
                            (@absent, @owner, @account, 'v3', 'message', 'group', 'server', 'channel', 'allowed', NULL, 'v3',
                                'lol', 'ignored', 'agent_name_not_present', NULL, 'voice', @binding, NULL, now() - interval '10 seconds'),
                            (@pending, @owner, @account, 'v4', 'message', 'group', 'server', 'channel', 'allowed', NULL, 'v4',
                                'still deciding', 'processing', NULL, NULL, 'voice', @binding, NULL, now());
                        -- The agent's reply to Sam, its audio started 25 seconds ago and still playing.
                        INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, channel_origin_event_id)
                            VALUES (@run, @owner, @conversation, 'running', now() - interval '29 seconds', @called);
                        INSERT INTO channel_voice_outbox (id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                                native_scope_id, native_conversation_id, content, status, first_audio_at, created_at)
                            VALUES (gen_random_uuid(), @owner, @account, @binding, @called, @run, 'server', 'channel', 'It is noon.',
                                'playing', now() - interval '25 seconds', now() - interval '28 seconds');
                        """, connection);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("account", accountId);
                    seed.Parameters.AddWithValue("binding", bindingId);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    seed.Parameters.AddWithValue("called", called);
                    seed.Parameters.AddWithValue("mentioned", mentioned);
                    seed.Parameters.AddWithValue("absent", absent);
                    seed.Parameters.AddWithValue("pending", pending);
                    seed.Parameters.AddWithValue("run", Guid.NewGuid());
                    await seed.ExecuteNonQueryAsync();
                }
                // The hosted worker may be scoring the same binding (its start sweep): both settle on one row per event.
                await factory.Services.GetRequiredService<ChannelAddresseeShadowWorker>().ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None);
                // History before each line: nothing before Sam's; then Sam's line and the agent's reply, still playing (Kyle's
                // own lines are the player's, the last one's history holds them too).
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var lines = new NpgsqlCommand(
                        "SELECT history_lines FROM channel_addressee_scores WHERE event_id = ANY(@ids) ORDER BY occurred_at", connection);
                    lines.Parameters.AddWithValue("ids", new[] { called, mentioned, absent });
                    var counts = new List<short>();
                    await using var reader = await lines.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) counts.Add(reader.GetInt16(0));
                    Assert.Equal([(short)0, (short)2, (short)3], counts);
                }

                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                var items = root.GetProperty("items").EnumerateArray().ToArray();
                // Decided messages only (not the one still processing), newest first.
                Assert.Equal([absent, mentioned, called], items.Select(item => item.GetProperty("eventId").GetGuid()));
                Assert.False(root.GetProperty("hasMoreBefore").GetBoolean());
                Assert.Equal(["Allowed", "Kyle K", "Sam"], items.Select(item => item.GetProperty("speaker").GetString()));
                Assert.Equal(["dormant", "dormant", "admitted"], items.Select(item => item.GetProperty("state").GetString()));
                Assert.Equal("lol", items[0].GetProperty("text").GetString());
                var decisions = items.Select(item => item.GetProperty("score").GetProperty("decisions")).ToArray();
                Assert.Equal([("ignore", "none", "ignore"), ("ignore", "mention", "respond"), ("respond", "call", "respond")],
                    decisions.Select(d => (d.GetProperty("live").GetString(), d.GetProperty("liveReason").GetString(), d.GetProperty("legacy").GetString())));
                var score = items[2].GetProperty("score");
                Assert.Equal(AudienceModel.Release, score.GetProperty("release").GetString());
                if (AudienceModel.IsPresent(AudienceParityTests.ModelDirectory))
                {
                    Assert.Equal(JsonValueKind.Null, score.GetProperty("error").ValueKind);
                    Assert.Equal(("respond", "call"), (decisions[2].GetProperty("shadow").GetString(), decisions[2].GetProperty("shadowReason").GetString()));
                    // The agent first, then the other speakers of the week before the line; never the speaker.
                    Assert.Equal(["Runner"], score.GetProperty("people").EnumerateArray().Select(person => person.GetProperty("label").GetString()));
                    var people = items[0].GetProperty("score").GetProperty("people").EnumerateArray().ToArray();
                    Assert.Equal(["Runner", "Sam"], people.Select(person => person.GetProperty("label").GetString()));
                    score = items[0].GetProperty("score");
                    Assert.True(people[0].GetProperty("isAgent").GetBoolean());
                    Assert.Equal(score.GetProperty("agentProbability").GetDouble(), people[0].GetProperty("probability").GetDouble());
                    Assert.True(score.GetProperty("latencyMs").GetDouble() > 0);
                }
                else
                {
                    Assert.StartsWith("model_unavailable", score.GetProperty("error").GetString(), StringComparison.Ordinal);
                    Assert.Equal(JsonValueKind.Null, decisions[2].GetProperty("shadow").ValueKind);
                    Assert.Empty(score.GetProperty("people").EnumerateArray());
                }

                // Paging: the newest one item, then older ones before it (exclusive bounds, an event id to break ties).
                using var first = await client.GetAsync($"/api/conversations/{conversation.Id}/channel-chatter?limit=1");
                var page = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
                Assert.True(page.GetProperty("hasMoreBefore").GetBoolean());
                var newest = page.GetProperty("items")[0];
                var before = Uri.EscapeDataString(newest.GetProperty("occurredAt").GetString()!);
                using var older = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/channel-chatter?before={before}&beforeEventId={newest.GetProperty("eventId").GetGuid()}");
                Assert.Equal([mentioned, called], JsonDocument.Parse(await older.Content.ReadAsStringAsync()).RootElement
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

                // Pruning the payload removes the scene's names with the text.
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
                Assert.Equal(JsonValueKind.Null, prunedItems[1].GetProperty("text").ValueKind);
                Assert.Empty(prunedItems[1].GetProperty("score").GetProperty("people").EnumerateArray());
                Assert.Equal("Allowed", prunedItems[1].GetProperty("speaker").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }

        // A native delete or edit of a chatter message reaches the page showing it, and an edit is scored again at once (the
        // shadow worker is signalled), however old the message: its scene is read at its own time.
        [PostgreSqlFact]
        public async Task MutationsAnnounceTheirChatterAndEditsAreScoredAgain()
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
                var shadow = factory.Services.GetRequiredService<ChannelAddresseeShadowWorker>();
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
                Task<long> Rows(Guid id) => ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM channel_addressee_scores WHERE event_id=@id", id);
                using var subscription = factory.Services.GetRequiredService<UserNotificationBroadcaster>().Subscribe(owner.Id)!;
                List<(Guid Conversation, Guid Event)> Announced()
                {
                    var changes = new List<(Guid, Guid)>();
                    while (subscription.Reader.TryRead(out var item))
                        if (item.Chatter is { } change) changes.Add((change.ConversationId, change.EventId));
                    return changes;
                }

                var old = await SendAsync("old", "meet at 5");
                var gone = await SendAsync("gone", "my password is hunter2");
                var addressed = await SendAsync("addressed", "Nova, what time is it?");
                Assert.Equal("admitted", await ScalarAsync<string>(connectionString, "SELECT status FROM channel_inbound_events WHERE id=@id", addressed.Id));
                Assert.Equal(3, await shadow.ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None));
                Announced();

                // An unaddressed message deleted: the page hears of it, in the binding's conversation; nothing is scored again.
                await DeleteAsync("gone");
                Assert.Equal([(conversation.Id, gone.Id)], Announced());
                Assert.False(shadow.IsSignalled(owner.Id, bindingId));
                Assert.True(await IsNullAsync(connectionString, "SELECT people FROM channel_addressee_scores WHERE event_id=@id", gone.Id));

                // An admitted message edited while its run waits: its score is retired, the page hears of it, and the worker is
                // signalled, so the new text is scored now.
                await EditAsync("addressed", "Nova, what day is it?");
                Assert.Equal([(conversation.Id, addressed.Id)], Announced());
                Assert.True(shadow.IsSignalled(owner.Id, bindingId));
                Assert.Equal(0L, await Rows(addressed.Id));
                Assert.Equal(1, await shadow.ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None));
                Assert.Equal(1L, await Rows(addressed.Id));
                Announced();

                // Deleted with its waiting run: the deletion marker replaces the text, the labels go, the page hears of it.
                await DeleteAsync("addressed");
                Assert.Equal([(conversation.Id, addressed.Id)], Announced());
                Assert.True(await IsNullAsync(connectionString, "SELECT people FROM channel_addressee_scores WHERE event_id=@id", addressed.Id));

                // A message older than the worker's day, edited: decided again and scored again, at its own time (nothing
                // was said in the window before it then, though three lines came within minutes of it now).
                await ExecuteAsync(connectionString, """
                    UPDATE channel_inbound_events SET created_at=created_at - interval '2 days', occurred_at=occurred_at - interval '2 days'
                    WHERE id=@id
                    """, old.Id);
                await EditAsync("old", "meet at 6");
                Assert.Equal([(conversation.Id, old.Id)], Announced());
                Assert.Equal(old.Id, (await ProcessNextAsync()).Id);
                Assert.Equal("ignored/agent_name_not_present", await ScalarAsync<string>(connectionString,
                    "SELECT status || '/' || disposition FROM channel_inbound_events WHERE id=@id", old.Id));
                Assert.Equal(0L, await Rows(old.Id));
                Assert.Equal(1, await shadow.ScoreBindingAsync(owner.Id, bindingId, CancellationToken.None));
                Assert.Equal((short)0, await ScalarAsync<short>(connectionString,
                    "SELECT history_lines FROM channel_addressee_scores WHERE event_id=@id", old.Id));
                Assert.True(await ScalarAsync<bool>(connectionString,
                    "SELECT s.occurred_at = e.occurred_at AND s.occurred_at < now() - interval '1 day' FROM channel_addressee_scores s JOIN channel_inbound_events e ON e.id=s.event_id WHERE s.event_id=@id",
                    old.Id));
                Assert.Contains((conversation.Id, old.Id), Announced());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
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
                var (humans, source, crowd) = await factory.Services.GetRequiredService<AudienceRoster>().ReadHumansAsync(ownerDb.Connection,
                    owner.Id, bindingId, new("text", "Runner", conversation.Id, null), "allowed", DateTime.UtcNow, CancellationToken.None);
                Assert.Equal(AudienceRosterSource.Activity, source);
                Assert.Equal(["lee"], humans.Select(human => human.NativeUserId));
                Assert.Equal(1, crowd.Speakers);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
        }
    }
}
