using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Who may do what to a shared connection and a private binding (spec 10.1, AC27, AC28).</summary>
public sealed partial class ChannelManagementPostgreSqlTests
{
    /// <summary>One connection as listed: the list is shared across every test's connections.</summary>
    private static async Task<string> AccountJsonAsync(HttpClient client, Guid account) =>
        Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/channel-accounts"))!,
            item => item.GetProperty("id").GetGuid() == account).GetRawText();

    private sealed class SharedConnection : IAsyncDisposable
    {
        internal required string Cs { get; init; }
        internal required CurrentUser Creator { get; init; }
        internal required CurrentUser Other { get; init; }
        internal required DatabaseApplicationFactory CreatorFactory { get; init; }
        internal required DatabaseApplicationFactory OtherFactory { get; init; }
        internal required HttpClient CreatorClient { get; init; }
        internal required HttpClient OtherClient { get; init; }
        internal required Guid Account { get; init; }
        internal required TestChannelPlugin Plugin { get; init; }

        internal static async Task<SharedConnection> CreateAsync()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var creator = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"shared-creator-{Guid.NewGuid():N}", "Creator"));
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"shared-other-{Guid.NewGuid():N}", "Other"));
            var plugin = new TestChannelPlugin();
            var creatorFactory = new DatabaseApplicationFactory(cs, creator, configureServices: services => services.AddSingleton<IChannelPlugin>(plugin));
            var otherFactory = new DatabaseApplicationFactory(cs, other, configureServices: services => services.AddSingleton<IChannelPlugin>(plugin));
            var creatorClient = creatorFactory.CreateClient();
            var otherClient = otherFactory.CreateClient();
            using var created = await creatorClient.PostAsJsonAsync("/api/channel-accounts", new
            {
                name = "Shared bot",
                type = TestChannelPlugin.Type,
                configuration = new { endpoint = "https://channels.example/api/" }
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var account = (await Json(created)).GetProperty("id").GetGuid();
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var ready = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=TRUE, authentication_state='authenticated', authentication_display_name='Bot' WHERE id=@id", connection);
                ready.Parameters.AddWithValue("id", account);
                await ready.ExecuteNonQueryAsync();
            }
            return new()
            {
                Cs = cs,
                Creator = creator,
                Other = other,
                CreatorFactory = creatorFactory,
                OtherFactory = otherFactory,
                CreatorClient = creatorClient,
                OtherClient = otherClient,
                Account = account,
                Plugin = plugin
            };
        }

        internal async Task<HttpResponseMessage> BindAsync(HttpClient client, Guid agent, string? scope, string conversation, string? thread,
            string kind = "group", Guid? project = null, Guid? node = null) =>
            await client.PostAsJsonAsync("/api/channel-bindings", new
            {
                accountId = Account,
                agentId = agent,
                displayName = "Route",
                conversationKind = kind,
                nativeScopeId = scope,
                nativeConversationId = conversation,
                nativeThreadId = thread,
                projectId = project,
                nodeId = node,
                enabled = true,
                allowedUsers = new[] { new { nativeUserId = "user-7", displayName = "Allowed", enabled = true } }
            });

        public async ValueTask DisposeAsync()
        {
            CreatorClient.Dispose();
            OtherClient.Dispose();
            await CreatorFactory.DisposeAsync();
            await OtherFactory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(Cs, Creator.Id, Other.Id);
        }
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelGlobalManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AnOccupiedAddressSaysOnlyThatAndAnotherAdministratorCannotReachTheBinding()
        {
            await using var fixture = await SharedConnection.CreateAsync();
            var privateAgent = await CreateAgent(fixture.CreatorClient, "Private helper with a secret name");
            var otherAgent = await CreateAgent(fixture.OtherClient, "Other helper");

            foreach (var (scope, thread, kind) in new (string?, string?, string)[] { ("guild", "post", "group"), ("guild", null, "group") })
            {
                using var taken = await fixture.BindAsync(fixture.CreatorClient, privateAgent, scope, "room", thread, kind);
                Assert.Equal(HttpStatusCode.Created, taken.StatusCode);
                var bindingId = (await Json(taken)).GetProperty("id").GetGuid();

                using var collision = await fixture.BindAsync(fixture.OtherClient, otherAgent, scope, "room", thread, kind);
                Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
                var body = await collision.Content.ReadAsStringAsync();
                Assert.Equal("That native address is already occupied.", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
                // No private target detail of the holder.
                Assert.DoesNotContain("secret name", body);
                Assert.DoesNotContain(bindingId.ToString(), body);
                Assert.DoesNotContain(privateAgent.ToString(), body);
                Assert.DoesNotContain(fixture.Creator.Id.ToString(), body);

                // Moving an own binding onto it gets the same answer.
                using var own = await fixture.BindAsync(fixture.OtherClient, otherAgent, scope, $"free-{Guid.NewGuid():N}", thread, kind);
                Assert.Equal(HttpStatusCode.Created, own.StatusCode);
                var ownBinding = await Json(own);
                using var move = await fixture.OtherClient.PutAsJsonAsync($"/api/channel-bindings/{ownBinding.GetProperty("id").GetGuid()}", new
                {
                    accountId = fixture.Account,
                    agentId = otherAgent,
                    displayName = "Route",
                    conversationKind = kind,
                    nativeScopeId = scope,
                    nativeConversationId = "room",
                    nativeThreadId = thread,
                    enabled = true,
                    expectedRevision = ownBinding.GetProperty("revision").GetInt64(),
                    allowedUsers = new[] { new { nativeUserId = "user-7", displayName = "Allowed", enabled = true } }
                });
                Assert.Equal(HttpStatusCode.Conflict, move.StatusCode);
                Assert.Equal("That native address is already occupied.", (await Json(move)).GetProperty("error").GetString());

                // A shared connection shows no one else's binding; only its owner can manage it.
                Assert.Equal(HttpStatusCode.NotFound, (await fixture.OtherClient.DeleteAsync($"/api/channel-bindings/{bindingId}")).StatusCode);
                using var read = await fixture.OtherClient.GetAsync("/api/channel-bindings");
                Assert.DoesNotContain(bindingId.ToString(), await read.Content.ReadAsStringAsync());
                using var accounts = await fixture.OtherClient.GetAsync("/api/channel-accounts");
                var account = Assert.Single(JsonDocument.Parse(await accounts.Content.ReadAsStringAsync()).RootElement.EnumerateArray(),
                    item => item.GetProperty("id").GetGuid() == fixture.Account);
                Assert.Equal(1, account.GetProperty("bindingCount").GetInt32());

                // Diagnostics show the route by opaque ID and status, nothing about its target.
                using var routes = await fixture.OtherClient.GetAsync($"/api/channel-accounts/{fixture.Account}/routes");
                var diagnostics = await routes.Content.ReadAsStringAsync();
                Assert.Contains(bindingId.ToString(), diagnostics);
                Assert.DoesNotContain("room", diagnostics);
                Assert.DoesNotContain("secret name", diagnostics);
                Assert.DoesNotContain(fixture.Creator.Id.ToString(), diagnostics);

                Assert.Equal(HttpStatusCode.NoContent, (await fixture.CreatorClient.DeleteAsync($"/api/channel-bindings/{bindingId}")).StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, (await fixture.OtherClient.DeleteAsync($"/api/channel-bindings/{ownBinding.GetProperty("id").GetGuid()}")).StatusCode);
                using var closed = await fixture.OtherClient.GetAsync($"/api/channel-accounts/{fixture.Account}/routes");
                Assert.Contains(JsonDocument.Parse(await closed.Content.ReadAsStringAsync()).RootElement.EnumerateArray(),
                    route => route.GetProperty("bindingId").GetGuid() == bindingId && route.GetProperty("status").GetString() == "closed");
            }
        }

        // One connection, one bot, one voice room at a time (owner decision 2026-11-05, channels F10): each Administrator's voice
        // binding acts on and reports only its own room. In another Administrator's room the bot is reported only as in use there,
        // and leave refuses; join into the binding's own room moves it and says so without naming the room it left.
        [PostgreSqlFact]
        public async Task AVoiceBindingSeesAndLeavesOnlyItsOwnRoomButMayJoinIt()
        {
            await using var fixture = await SharedConnection.CreateAsync();
            var creatorAgent = await CreateAgent(fixture.CreatorClient, "Creator voice agent");
            var otherAgent = await CreateAgent(fixture.OtherClient, "Other voice agent");
            async Task<Guid> BindVoiceAsync(HttpClient client, Guid agent, string room)
            {
                using var created = await client.PostAsJsonAsync("/api/channel-bindings", new
                {
                    accountId = fixture.Account,
                    agentId = agent,
                    displayName = "Voice",
                    conversationKind = "group",
                    channelMode = "voice",
                    routingMode = "single",
                    nativeScopeId = "guild",
                    nativeConversationId = room,
                    nativeThreadId = (string?)null,
                    enabled = true,
                    allowedUsers = new[] { new { nativeUserId = "user-7", displayName = "Allowed", enabled = true } }
                });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                return (await Json(created)).GetProperty("id").GetGuid();
            }
            var mine = await BindVoiceAsync(fixture.CreatorClient, creatorAgent, "creator-room");
            var theirs = await BindVoiceAsync(fixture.OtherClient, otherAgent, "other-room");
            async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, Guid binding, string? operation)
            {
                using var response = operation is null
                    ? await client.GetAsync($"/api/channel-bindings/{binding}/voice")
                    : await client.PostAsync($"/api/channel-bindings/{binding}/voice/{operation}", null);
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }
            static void AssertRevealsNothing(string body)
            {
                Assert.DoesNotContain("other-room", body);
                Assert.DoesNotContain("guild", body);
                Assert.DoesNotContain("other-speaker", body);
                Assert.DoesNotContain("other-listener", body);
            }
            var otherRoom = new ChannelVoiceSession("connected", "guild", "other-room", DateTime.UtcNow,
                [new("other-speaker", false, false, false, false, false), new("other-listener", true, false, false, false, false)],
                MediaReady: true, MediaState: "duplexReady", CanListen: true, CanSpeak: true);

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(fixture.OtherClient, theirs, "join")).Status);
            fixture.Plugin.PlaceVoice(fixture.Account, otherRoom);
            var (ownerStatus, ownerBody) = await SendAsync(fixture.OtherClient, theirs, null);
            Assert.Equal(HttpStatusCode.OK, ownerStatus);
            var ownerView = JsonDocument.Parse(ownerBody).RootElement;
            Assert.Equal("connected", ownerView.GetProperty("status").GetString());
            Assert.Equal("other-room", ownerView.GetProperty("conversationId").GetString());
            Assert.Equal(["other-listener", "other-speaker"], ownerView.GetProperty("participants").EnumerateArray()
                .Select(participant => participant.GetProperty("nativeUserId").GetString()).Order(StringComparer.Ordinal));

            // GET (the read): only that the bot is in use in another Administrator's room.
            var (readStatus, readBody) = await SendAsync(fixture.CreatorClient, mine, null);
            Assert.Equal(HttpStatusCode.OK, readStatus);
            var read = JsonDocument.Parse(readBody).RootElement;
            Assert.Equal("otherAdministrator", read.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, read.GetProperty("scopeId").ValueKind);
            Assert.Equal(JsonValueKind.Null, read.GetProperty("conversationId").ValueKind);
            Assert.Equal(JsonValueKind.Null, read.GetProperty("joinedAt").ValueKind);
            Assert.Equal(0, read.GetProperty("participants").GetArrayLength());
            Assert.False(read.GetProperty("canListen").GetBoolean());
            AssertRevealsNothing(readBody);

            // Leave refuses with the same explanation and changes nothing.
            var (leaveStatus, leaveBody) = await SendAsync(fixture.CreatorClient, mine, "leave");
            Assert.Equal(HttpStatusCode.Conflict, leaveStatus);
            Assert.Equal("The bot is in use in another Administrator's voice room. Leave acts only on this binding's room; nothing was changed.",
                JsonDocument.Parse(leaveBody).RootElement.GetProperty("error").GetString());
            AssertRevealsNothing(leaveBody);
            Assert.Equal(otherRoom, fixture.Plugin.VoiceSession(fixture.Account));

            // The holder's view is unchanged: its room, roster and media.
            var (afterStatus, afterBody) = await SendAsync(fixture.OtherClient, theirs, null);
            Assert.Equal(HttpStatusCode.OK, afterStatus);
            Assert.Equal(ownerBody, afterBody);

            // Join into the binding's own room is allowed and says it moved the bot, without naming the room it left.
            var (moveStatus, moveBody) = await SendAsync(fixture.CreatorClient, mine, "join");
            Assert.Equal(HttpStatusCode.OK, moveStatus);
            var moved = JsonDocument.Parse(moveBody).RootElement;
            Assert.Equal("connected", moved.GetProperty("status").GetString());
            Assert.Equal("creator-room", moved.GetProperty("conversationId").GetString());
            Assert.True(moved.GetProperty("movedFromAnotherAdministrator").GetBoolean());
            Assert.DoesNotContain("other-room", moveBody);
            Assert.DoesNotContain("other-speaker", moveBody);
            Assert.Equal("creator-room", fixture.Plugin.VoiceSession(fixture.Account)?.ConversationId);
            // Now the other Administrator is the one outside.
            var (theirReadStatus, theirReadBody) = await SendAsync(fixture.OtherClient, theirs, null);
            Assert.Equal(HttpStatusCode.OK, theirReadStatus);
            Assert.Equal("otherAdministrator", JsonDocument.Parse(theirReadBody).RootElement.GetProperty("status").GetString());
            Assert.DoesNotContain("creator-room", theirReadBody);
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(fixture.OtherClient, theirs, "leave")).Status);
            Assert.Equal("creator-room", fixture.Plugin.VoiceSession(fixture.Account)?.ConversationId);
            // A join within the own room moves nothing from anyone.
            var (rejoinStatus, rejoinBody) = await SendAsync(fixture.CreatorClient, mine, "join");
            Assert.Equal(HttpStatusCode.OK, rejoinStatus);
            Assert.False(JsonDocument.Parse(rejoinBody).RootElement.GetProperty("movedFromAnotherAdministrator").GetBoolean());

            // A room no binding chose is only "not in this room": nothing of it is reported, and leave does not act on it.
            fixture.Plugin.PlaceVoice(fixture.Account, otherRoom with { ConversationId = "unbound-room" });
            foreach (var operation in new[] { null, "leave" })
            {
                var (status, body) = await SendAsync(fixture.CreatorClient, mine, operation);
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal("disconnected", JsonDocument.Parse(body).RootElement.GetProperty("status").GetString());
                Assert.DoesNotContain("unbound-room", body);
                Assert.DoesNotContain("other-speaker", body);
            }
            Assert.Equal("unbound-room", fixture.Plugin.VoiceSession(fixture.Account)?.ConversationId);
            var (fromUnboundStatus, fromUnboundBody) = await SendAsync(fixture.CreatorClient, mine, "join");
            Assert.Equal(HttpStatusCode.OK, fromUnboundStatus);
            Assert.False(JsonDocument.Parse(fromUnboundBody).RootElement.GetProperty("movedFromAnotherAdministrator").GetBoolean());

            // In its own room the binding still leaves.
            var (ownLeaveStatus, ownLeaveBody) = await SendAsync(fixture.CreatorClient, mine, "leave");
            Assert.Equal(HttpStatusCode.OK, ownLeaveStatus);
            Assert.Equal("disconnected", JsonDocument.Parse(ownLeaveBody).RootElement.GetProperty("status").GetString());
            Assert.False(fixture.Plugin.IsVoiceConnected(fixture.Account));

            // The adapter checks the room and leaves as one step: a move into the other Administrator's room just before it (a
            // join or voice-follow at that moment) is left alone, by the binding's leave and by its deletion.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(fixture.CreatorClient, mine, "join")).Status);
            fixture.Plugin.DuringVoiceLeave = () =>
            {
                fixture.Plugin.PlaceVoice(fixture.Account, otherRoom);
                return Task.CompletedTask;
            };
            var (racedStatus, racedBody) = await SendAsync(fixture.CreatorClient, mine, "leave");
            Assert.Equal(HttpStatusCode.Conflict, racedStatus);
            AssertRevealsNothing(racedBody);
            Assert.Equal(otherRoom, fixture.Plugin.VoiceSession(fixture.Account));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(fixture.CreatorClient, mine, "join")).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await fixture.CreatorClient.DeleteAsync($"/api/channel-bindings/{mine}")).StatusCode);
            Assert.Equal(otherRoom, fixture.Plugin.VoiceSession(fixture.Account));
            fixture.Plugin.DuringVoiceLeave = null;
        }

        [PostgreSqlFact]
        public async Task ABindingSelectsOnlyItsOwnersTargetsAndKeepsItsNodeRestriction()
        {
            await using var fixture = await SharedConnection.CreateAsync();
            var foreignAgent = await CreateAgent(fixture.CreatorClient, "Creator agent");
            var ownAgent = await CreateAgent(fixture.OtherClient, "Other agent");

            // Another owner's agent: not found, as if it did not exist.
            using var foreignAgentBinding = await fixture.BindAsync(fixture.OtherClient, foreignAgent, "guild", "agent-room", null);
            Assert.Equal(HttpStatusCode.NotFound, foreignAgentBinding.StatusCode);

            // Another owner's project: refused, with nothing about it.
            var foreignProject = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(fixture.Cs))
            {
                await connection.OpenAsync();
                await using var project = new NpgsqlCommand("""
                    INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit)
                    VALUES (@id, @owner, 'Creator project', 'main', 'ready', repeat('a', 40))
                    """, connection);
                project.Parameters.AddWithValue("id", foreignProject);
                project.Parameters.AddWithValue("owner", fixture.Creator.Id);
                await project.ExecuteNonQueryAsync();
            }
            using var foreignProjectBinding = await fixture.BindAsync(fixture.OtherClient, ownAgent, "guild", "project-room", null, project: foreignProject);
            Assert.False(foreignProjectBinding.IsSuccessStatusCode);
            Assert.DoesNotContain("Creator project", await foreignProjectBinding.Content.ReadAsStringAsync());

            // Another owner's device: refused in the API whichever restriction is asked for, and by the database.
            var foreignDevice = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(fixture.Cs))
            {
                await connection.OpenAsync();
                await using var device = new NpgsqlCommand("""
                    INSERT INTO companion_devices (id, owner_user_id, state, hostname, public_key_spki, spki_sha256, registered_at)
                    VALUES (@id, @owner, 'active', 'creator-pc', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp())
                    """, connection);
                device.Parameters.AddWithValue("id", foreignDevice);
                device.Parameters.AddWithValue("owner", fixture.Creator.Id);
                await device.ExecuteNonQueryAsync();
            }
            foreach (var restricted in new[] { true, false })
            {
                using var foreignNode = await fixture.OtherClient.PostAsJsonAsync("/api/channel-bindings", new
                {
                    accountId = fixture.Account,
                    agentId = ownAgent,
                    displayName = "Route",
                    conversationKind = "group",
                    nativeScopeId = "guild",
                    nativeConversationId = "node-room",
                    nodeId = foreignDevice,
                    nodeRestricted = restricted,
                    enabled = true,
                    allowedUsers = new[] { new { nativeUserId = "user-7", displayName = "Allowed", enabled = true } }
                });
                Assert.False(foreignNode.IsSuccessStatusCode);
                Assert.DoesNotContain("creator-pc", await foreignNode.Content.ReadAsStringAsync());
            }

            // The restriction defaults to enabled, a binding keeps what was chosen through suspension and resume, and
            // the raw column cannot name a device of another owner.
            using var plain = await fixture.BindAsync(fixture.OtherClient, ownAgent, "guild", "restricted", null);
            Assert.Equal(HttpStatusCode.Created, plain.StatusCode);
            var plainBinding = await Json(plain);
            Assert.True(plainBinding.GetProperty("nodeRestricted").GetBoolean());
            using var unrestricted = await fixture.OtherClient.PostAsJsonAsync("/api/channel-bindings", new
            {
                accountId = fixture.Account,
                agentId = ownAgent,
                displayName = "Route",
                conversationKind = "group",
                nativeScopeId = "guild",
                nativeConversationId = "unrestricted",
                nodeRestricted = false,
                enabled = true,
                allowedUsers = new[] { new { nativeUserId = "user-7", displayName = "Allowed", enabled = true } }
            });
            Assert.Equal(HttpStatusCode.Created, unrestricted.StatusCode);
            var unrestrictedId = (await Json(unrestricted)).GetProperty("id").GetGuid();
            await using (var connection = new NpgsqlConnection(fixture.Cs))
            {
                await connection.OpenAsync();
                await using var forged = new NpgsqlCommand("UPDATE channel_bindings SET node_id=@device WHERE id=@id", connection);
                forged.Parameters.AddWithValue("device", foreignDevice);
                forged.Parameters.AddWithValue("id", unrestrictedId);
                await Assert.ThrowsAsync<PostgresException>(() => forged.ExecuteNonQueryAsync());
            }
            await fixture.OtherFactory.Services.GetRequiredService<ChannelRouteLifecycle>()
                .SuspendBindingsAsync(fixture.Other.Id, fixture.Account, "owner_ineligible", CancellationToken.None);
            var bindings = await fixture.OtherClient.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings");
            var suspended = Assert.Single(bindings!, item => item.GetProperty("id").GetGuid() == unrestrictedId);
            Assert.False(suspended.GetProperty("enabled").GetBoolean());
            Assert.Equal("owner_ineligible", suspended.GetProperty("suspendedReason").GetString());
            Assert.False(suspended.GetProperty("nodeRestricted").GetBoolean());

            // The owner's explicit save resumes it and clears the suspension.
            using var resume = await fixture.OtherClient.PutAsJsonAsync($"/api/channel-bindings/{unrestrictedId}", new
            {
                accountId = fixture.Account,
                agentId = ownAgent,
                displayName = "Route",
                conversationKind = "group",
                nativeScopeId = "guild",
                nativeConversationId = "unrestricted",
                enabled = true,
                expectedRevision = suspended.GetProperty("revision").GetInt64(),
                allowedUsers = new[] { new { nativeUserId = "user-7", displayName = "Allowed", enabled = true } }
            });
            Assert.Equal(HttpStatusCode.OK, resume.StatusCode);
            var resumed = await Json(resume);
            Assert.True(resumed.GetProperty("enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, resumed.GetProperty("suspendedReason").ValueKind);
            Assert.False(resumed.GetProperty("nodeRestricted").GetBoolean());
        }

        [PostgreSqlFact]
        public async Task AnyAdministratorManagesTheConnectionAndAnOrdinaryUserHasNoChannelApi()
        {
            await using var fixture = await SharedConnection.CreateAsync();
            var creatorAgent = await CreateAgent(fixture.CreatorClient, "Creator agent");
            using var bound = await fixture.BindAsync(fixture.CreatorClient, creatorAgent, "guild", "room", null);
            Assert.Equal(HttpStatusCode.Created, bound.StatusCode);
            var binding = (await Json(bound)).GetProperty("id").GetGuid();

            // Disabling is available to another administrator, and it fences for the creator's binding too.
            var account = Assert.Single((await fixture.OtherClient.GetFromJsonAsync<JsonElement[]>("/api/channel-accounts"))!,
                item => item.GetProperty("id").GetGuid() == fixture.Account);
            using var disable = await fixture.OtherClient.PutAsJsonAsync($"/api/channel-accounts/{fixture.Account}", new
            {
                name = "Shared bot",
                configuration = new { endpoint = "https://channels.example/api/" },
                enabled = false,
                expectedRevision = account.GetProperty("revision").GetInt64()
            });
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            await using (var connection = new NpgsqlConnection(fixture.Cs))
            {
                await connection.OpenAsync();
                await using var read = new NpgsqlCommand("""
                    SELECT connection_generation, (SELECT count(*) FROM channel_connection_maintenance m WHERE m.account_id=a.id AND m.owner_user_id=@owner)
                    FROM channel_accounts a WHERE a.id=@id
                    """, connection);
                read.Parameters.AddWithValue("id", fixture.Account);
                read.Parameters.AddWithValue("owner", fixture.Creator.Id);
                await using var reader = await read.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(2L, reader.GetInt64(0));
                Assert.Equal(1L, reader.GetInt64(1));
            }

            // Deleted by that other administrator: the row is a tombstone, the creator's binding stays theirs.
            Assert.Equal(HttpStatusCode.NoContent, (await fixture.OtherClient.DeleteAsync($"/api/channel-accounts/{fixture.Account}")).StatusCode);
            var remaining = await fixture.OtherClient.GetFromJsonAsync<JsonElement[]>("/api/channel-accounts");
            Assert.DoesNotContain(remaining!, item => item.GetProperty("id").GetGuid() == fixture.Account);
            await fixture.OtherFactory.Services.GetRequiredService<ChannelRouteLifecycle>().RunConnectionMaintenanceAsync(CancellationToken.None);
            var creatorBindings = await fixture.CreatorClient.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings");
            var kept = Assert.Single(creatorBindings!, item => item.GetProperty("id").GetGuid() == binding);
            Assert.False(kept.GetProperty("enabled").GetBoolean());
            Assert.Equal("connection_deleted", kept.GetProperty("suspendedReason").GetString());
            // Its owner can still remove it.
            Assert.Equal(HttpStatusCode.NoContent, (await fixture.CreatorClient.DeleteAsync($"/api/channel-bindings/{binding}")).StatusCode);

            // An ordinary User: every channel route is refused, without a binding or connection to learn from.
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fixture.Cs, $"shared-user-{Guid.NewGuid():N}", "Ordinary"));
            try
            {
                await using var userFactory = new DatabaseApplicationFactory(fixture.Cs, user with { Role = AccountRoles.User });
                using var client = userFactory.CreateClient();
                foreach (var path in new[] { "/api/channel-accounts", "/api/channel-bindings", $"/api/channel-accounts/{fixture.Account}/runtime",
                    $"/api/channel-accounts/{fixture.Account}/routes", $"/api/channel-bindings/{binding}/voice", "/api/channel-plugins" })
                    Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
                using var create = await client.PostAsJsonAsync("/api/channel-accounts", new { name = "Mine", type = "x", configuration = new { } });
                Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
                using var bind = await client.PostAsJsonAsync("/api/channel-bindings", new { accountId = fixture.Account });
                Assert.Equal(HttpStatusCode.Forbidden, bind.StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/channel-bindings/{binding}")).StatusCode);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.Cs, user.Id); }
        }
    }
}
