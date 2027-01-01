using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>A person's own order of the chats, the projects and a project's conversations (ListOrder, docs/api.md "List order").</summary>
public sealed class ListOrderPostgreSqlTests
{
    private static readonly DateTime Start = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Database => PostgreSqlFactAttribute.ConnectionString!;

    [PostgreSqlFact]
    public async Task TheFirstMoveKeepsTheOrderThePersonSawAndNothingMovesByItselfAfterIt()
    {
        await using var lists = await Lists.StartAsync();
        var chats = await lists.ChatsAsync(7);
        // The oldest had the latest turn, so it leads the automatic order.
        await lists.TurnAsync(chats[0], Start.AddDays(1));
        Guid[] order = [chats[0], chats[6], chats[5], chats[4], chats[3], chats[2], chats[1]];
        Assert.Equal(order, await lists.PagesAsync(3));
        Assert.All(await lists.RowsAsync(), row => Assert.False(row.TryGetProperty("position", out _)));

        var written = await lists.MoveAsync("chats", chats[4], chats[2]);
        order = [chats[0], chats[6], chats[5], chats[3], chats[2], chats[4], chats[1]];
        // The answer places every row, so the page that moved it needs no read.
        Assert.Equal(order, written.OrderByDescending(place => place.Value).Select(place => place.Key));
        foreach (var limit in new[] { 1, 2, 3, 100 }) Assert.Equal(order, await lists.PagesAsync(limit));
        Assert.Equal(written.OrderByDescending(place => place.Value).Select(place => place.Value),
            (await lists.RowsAsync()).Select(row => row.GetProperty("position").GetInt64()));

        // A turn dates its chat and moves nothing; a new chat leads, and so does one that the person puts there after it.
        await lists.TurnAsync(chats[1], Start.AddDays(2));
        Assert.Equal(order, await lists.PagesAsync(3));
        Assert.Equal(Start.AddDays(2), (await lists.RowsAsync())[^1].GetProperty("lastActivityAt").GetDateTimeOffset().UtcDateTime);
        var created = (await PostgresTestSupport.CreateConversation(lists.Client)).Id;
        order = [created, .. order];
        Assert.Equal(order, await lists.PagesAsync(3));
        Assert.Equal(chats[1], Assert.Single(await lists.MoveAsync("chats", chats[1], null)).Key);
        order = [chats[1], .. order[..^1]];
        Assert.Equal(order, await lists.PagesAsync(3));
        await lists.MoveAsync("chats", created, order[^1]);
        order = [order[0], .. order[2..], created];
        Assert.Equal(order, await lists.PagesAsync(2));

        // A position outlives its chat, and a read by ID says where a chat stands.
        var first = (await lists.Client.GetFromJsonAsync<ConversationPage<ConversationResponse>>("/api/conversations?limit=4", Token))!;
        using (var removed = await lists.Client.DeleteAsync($"/api/conversations/{order[3]}", Token)) Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(order[4..], (await lists.Client.GetFromJsonAsync<ConversationPage<ConversationResponse>>(
            $"/api/conversations?before={first.NextCursor}", Token))!.Conversations.Select(chat => chat.Id));
        var read = Assert.Single((await lists.Client.GetFromJsonAsync<ConversationPage<JsonElement>>($"/api/conversations?ids={created}", Token))!.Conversations);
        Assert.Equal((await lists.RowsAsync())[^1].GetProperty("position").GetInt64(), read.GetProperty("position").GetInt64());

        // What the page still showed but is gone: beside it, and itself.
        Assert.Equal(HttpStatusCode.Conflict, await lists.RefusedAsync("chats", created, order[3]));
        Assert.Equal(HttpStatusCode.NotFound, await lists.RefusedAsync("chats", order[3], null));

        // "Sort by latest activity" gives the automatic order back, with every turn since. A second press changes nothing.
        for (var press = 0; press < 2; press++)
            using (var sorted = await lists.Client.DeleteAsync("/api/list-orders/chats", Token)) Assert.Equal(HttpStatusCode.NoContent, sorted.StatusCode);
        Assert.Equal([created, chats[1], chats[0], .. order[1..3].Concat(order[4..^1]).Where(id => id != chats[0] && id != chats[1]).OrderByDescending(id => Array.IndexOf(chats, id))],
            await lists.PagesAsync(3));
        Assert.All(await lists.RowsAsync(), row => Assert.False(row.TryGetProperty("position", out _)));
    }

    // Many moves into the same places use up the room between two rows, which only a new write of the whole list gives back.
    [PostgreSqlFact]
    public async Task AnyRunOfMovesNewChatsAndDeletionsGivesTheOrderThePersonMade()
    {
        await using var lists = await Lists.StartAsync();
        var order = (await lists.ChatsAsync(8)).Reverse().ToList();
        var random = new Random(76);
        var written = 0;
        for (var step = 0; step < 160; step++)
        {
            if (step % 80 == 7)
            {
                order.Insert(0, (await PostgresTestSupport.CreateConversation(lists.Client)).Id);
            }
            else if (step % 20 == 13)
            {
                var gone = order[random.Next(order.Count)];
                order.Remove(gone);
                using var removed = await lists.Client.DeleteAsync($"/api/conversations/{gone}", Token);
                Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            }
            else
            {
                // Mostly the last one to the place below the first, so that this gap halves every time.
                var anywhere = step % 10 == 0;
                var moved = anywhere ? order[random.Next(order.Count)] : order[^1];
                order.Remove(moved);
                var at = anywhere ? random.Next(order.Count + 1) : 1;
                var places = await lists.MoveAsync("chats", moved, at == 0 ? null : order[at - 1]);
                order.Insert(at, moved);
                if (places.Count > 1) written++;
            }
            if (step % 8 == 0) Assert.Equal(order, await lists.PagesAsync(5));
        }
        Assert.Equal(order, await lists.PagesAsync(1));
        Assert.InRange(written, 2, 12);
    }

    [PostgreSqlFact]
    public async Task TwoDevicesThatMoveAtTheSameTimeEndInOneOrder()
    {
        await using var lists = await Lists.StartAsync();
        var chats = await lists.ChatsAsync(9);
        // Both start from the automatic order, so both find a list that nobody wrote yet.
        await Task.WhenAll(Device(0), Device(1), Device(2));
        var rows = await lists.RowsAsync();
        Assert.Equal(chats.Order(), rows.Select(row => row.GetProperty("id").GetGuid()).Order());
        var places = rows.Select(row => row.GetProperty("position").GetInt64()).ToArray();
        Assert.Equal(places.Distinct().OrderDescending(), places);
        // The last move of each stands where that device put it, unless a later one moved its neighbour: the pages agree at least.
        Assert.Equal(await lists.PagesAsync(100), await lists.PagesAsync(2));

        async Task Device(int device)
        {
            for (var move = 0; move < 12; move++) await lists.MoveAsync("chats", chats[(move * 2 + device) % 9], chats[(move * 5 + device + 4) % 9 is var after && after == (move * 2 + device) % 9 ? (after + 1) % 9 : after]);
        }
    }

    [PostgreSqlFact]
    public async Task ProjectsAndEachProjectsConversationsHaveAnOrderOfTheirOwn()
    {
        await using var lists = await Lists.StartAsync();
        var projects = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        for (var index = 0; index < projects.Length; index++)
            await ExecuteAsync(Database, """
                INSERT INTO projects (id, owner_user_id, name, default_branch, state, main_commit, created_at)
                VALUES (@id, @owner, @name, 'main', 'creating', NULL, @at);
                """, ("id", projects[index]), ("owner", lists.Owner), ("name", $"Project {index}"), ("at", Start.AddMinutes(index)));
        var chats = await lists.ChatsAsync(5);
        foreach (var chat in chats[..3]) await lists.IntoProjectAsync(chat, projects[0], Start);
        await lists.TurnAsync(chats[0], Start.AddHours(2));
        // The first project had the latest turn, and in it the first chat; the others by their creation.
        Assert.Equal([projects[0], projects[2], projects[1]], Automatic(await lists.ProjectsAsync()));
        Assert.All(await lists.ProjectsAsync(), row => Assert.Equal(JsonValueKind.Null, row.GetProperty("position").ValueKind));
        var conversations = await lists.ConversationsAsync(projects[0]);
        Assert.All(conversations, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("position").ValueKind));
        Assert.Equal(Start.AddHours(2), conversations.Single(row => row.GetProperty("conversationId").GetGuid() == chats[0]).GetProperty("lastActivityAt").GetDateTimeOffset().UtcDateTime);

        await lists.MoveAsync("projects", projects[1], projects[0]);
        Assert.Equal([projects[0], projects[1], projects[2]], Own(await lists.ProjectsAsync(), "id"));
        var project = projects[0].ToString("D");
        await lists.MoveAsync(project, chats[1], chats[0]);
        Assert.Equal([chats[0], chats[1], chats[2]], Own(await lists.ConversationsAsync(projects[0]), "conversationId"));
        // Each list on its own: the chats still have the automatic order.
        Assert.Equal([chats[4], chats[3]], await lists.PagesAsync(1));
        Assert.All(await lists.RowsAsync(), row => Assert.False(row.TryGetProperty("position", out _)));

        // A chat that moves into the project is new there, however old it is, and has left the chats.
        await lists.IntoProjectAsync(chats[3], projects[0], DateTime.UtcNow);
        Assert.Equal([chats[3], chats[0], chats[1], chats[2]], Own(await lists.ConversationsAsync(projects[0]), "conversationId"));
        Assert.Equal([chats[4]], await lists.PagesAsync(1));

        // No row goes into another list, and nobody orders what is not theirs.
        Assert.Equal(HttpStatusCode.NotFound, await lists.RefusedAsync("chats", chats[0], null));
        Assert.Equal(HttpStatusCode.NotFound, await lists.RefusedAsync(project, chats[4], null));
        Assert.Equal(HttpStatusCode.Conflict, await lists.RefusedAsync(project, chats[0], chats[4]));
        Assert.Equal(HttpStatusCode.NotFound, await lists.RefusedAsync(projects[1].ToString("D"), chats[0], null));
        Assert.Equal(HttpStatusCode.NotFound, await lists.RefusedAsync("agents", chats[4], null));
        Assert.Equal(HttpStatusCode.BadRequest, await lists.RefusedAsync("chats", chats[4], chats[4]));
        await using var other = await Lists.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, await other.RefusedAsync("projects", projects[0], null));
        Assert.Equal(HttpStatusCode.NotFound, await other.RefusedAsync(project, chats[0], null));
        using (var foreign = await other.Client.DeleteAsync($"/api/list-orders/{project}", Token)) Assert.Equal(HttpStatusCode.NoContent, foreign.StatusCode);
        Assert.Equal([chats[3], chats[0], chats[1], chats[2]], Own(await lists.ConversationsAsync(projects[0]), "conversationId"));

        foreach (var list in new[] { "projects", project })
            using (var sorted = await lists.Client.DeleteAsync($"/api/list-orders/{list}", Token)) Assert.Equal(HttpStatusCode.NoContent, sorted.StatusCode);
        Assert.All((await lists.ProjectsAsync()).Concat(await lists.ConversationsAsync(projects[0])), row => Assert.Equal(JsonValueKind.Null, row.GetProperty("position").ValueKind));

        static Guid[] Own(JsonElement[] rows, string id) =>
            [.. rows.OrderByDescending(row => row.GetProperty("position").GetInt64()).Select(row => row.GetProperty(id).GetGuid())];
        static Guid[] Automatic(JsonElement[] rows) => [.. rows.OrderByDescending(row =>
            row.GetProperty(row.GetProperty("lastActivityAt").ValueKind == JsonValueKind.Null ? "createdAt" : "lastActivityAt").GetDateTimeOffset()).Select(row => row.GetProperty("id").GetGuid())];
    }

    [PostgreSqlFact]
    public async Task EveryOpenPageHearsOfAMoveAndOfANewOrder()
    {
        await using var lists = await Lists.StartAsync();
        var chats = await lists.ChatsAsync(3);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        using var listener = new ConversationDirectoryListener(PostgresTestSupport.Configuration(Database, "unused", "unused"), readiness,
            lists.Services.GetRequiredService<UserNotificationBroadcaster>(), NullLogger<ConversationDirectoryListener>.Instance);
        using var response = await lists.Client.GetAsync("/api/notifications/events/v2", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var reader = new StreamReader(body);
        await listener.StartAsync(deadline.Token);
        try
        {
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
            Assert.Equal("""{"change":"resync"}""", await NextAsync());
            await lists.MoveAsync("chats", chats[0], null);
            Assert.Equal("""{"change":"reordered","list":"chats"}""", await NextAsync());
            var place = Assert.Single(await lists.MoveAsync("chats", chats[1], null)).Value;
            Assert.Equal($$"""{"change":"moved","list":"chats","itemId":"{{chats[1]}}","position":{{place}}}""", await NextAsync());
            Assert.Equal(HttpStatusCode.NotFound, await lists.RefusedAsync("chats", Guid.NewGuid(), null));
            using (var sorted = await lists.Client.DeleteAsync("/api/list-orders/chats", deadline.Token)) sorted.EnsureSuccessStatusCode();
            Assert.Equal("""{"change":"reordered","list":"chats"}""", await NextAsync());
        }
        finally { await listener.StopAsync(CancellationToken.None); }

        async Task<string> NextAsync() => (await SseFrames.NextAsync(reader, "conversations-changed", deadline.Token)).Data.GetRawText();
    }

    /// <summary>An account's lists, as its page reads and changes them.</summary>
    private sealed class Lists(DatabaseApplicationFactory factory, Guid owner, Guid agent, string workspaces) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = factory.CreateClient();
        internal IServiceProvider Services => factory.Services;
        internal Guid Owner => owner;

        internal static async Task<Lists> StartAsync()
        {
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Database, $"order-{Guid.NewGuid():N}", "List Order"));
            var agent = Guid.NewGuid();
            await ExecuteAsync(Database, "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', '')", ("agent", agent), ("owner", user.Id));
            var workspaces = Path.Combine(Path.GetTempPath(), $"harness-list-order-{agent:N}");
            return new(new DatabaseApplicationFactory(Database, user, workspaces), user.Id, agent, workspaces);
        }

        /// <summary>Chats without a turn, the oldest first.</summary>
        internal async Task<Guid[]> ChatsAsync(int count)
        {
            var chats = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            for (var index = 0; index < count; index++)
                await ExecuteAsync(Database, "INSERT INTO conversations (id, owner_user_id, agent_id, title, created_at) VALUES (@id, @owner, @agent, 'Garden', @at)",
                    ("id", chats[index]), ("owner", owner), ("agent", agent), ("at", Start.AddMinutes(index)));
            return chats;
        }

        internal Task TurnAsync(Guid conversation, DateTime at) => ExecuteAsync(Database,
            "INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at) VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded', @at, @at, @at)",
            ("owner", owner), ("conversation", conversation), ("at", at));

        internal Task IntoProjectAsync(Guid conversation, Guid project, DateTime at) => ExecuteAsync(Database, """
            INSERT INTO project_branches (conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit, worktree_state, created_at)
                VALUES (@conversation, @project, @owner, @agent, 'harness/' || @conversation::text, repeat('a', 40), 'pending', @at);
            INSERT INTO coding_conversations (conversation_id, owner_user_id, project_id) VALUES (@conversation, @owner, @project);
            """, ("conversation", conversation), ("project", project), ("owner", owner), ("agent", agent), ("at", at));

        internal async Task<Dictionary<Guid, long>> MoveAsync(string list, Guid id, Guid? after)
        {
            using var response = await Client.PutAsJsonAsync($"/api/list-orders/{list}", new { id, after }, Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("positions").Deserialize<Dictionary<Guid, long>>()!;
        }

        internal async Task<HttpStatusCode> RefusedAsync(string list, Guid id, Guid? after)
        {
            using var response = await Client.PutAsJsonAsync($"/api/list-orders/{list}", new { id, after }, Token);
            Assert.False(string.IsNullOrWhiteSpace((await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("error").GetString()));
            return response.StatusCode;
        }

        internal async Task<JsonElement[]> RowsAsync() => (await Client.GetFromJsonAsync<ConversationPage<JsonElement>>("/api/conversations?limit=100", Token))!.Conversations;
        internal async Task<JsonElement[]> ProjectsAsync() => (await Client.GetFromJsonAsync<JsonElement[]>("/api/projects", Token))!;
        internal async Task<JsonElement[]> ConversationsAsync(Guid project) => (await Client.GetFromJsonAsync<JsonElement[]>($"/api/projects/{project}/conversations", Token))!;

        /// <summary>Every chat as the pages of this size list them.</summary>
        internal async Task<List<Guid>> PagesAsync(int limit)
        {
            var seen = new List<Guid>();
            string? cursor = null;
            do
            {
                var page = (await Client.GetFromJsonAsync<ConversationPage<ConversationResponse>>(
                    $"/api/conversations?limit={limit}" + (cursor is null ? "" : "&before=" + Uri.EscapeDataString(cursor)), Token))!;
                seen.AddRange(page.Conversations.Select(chat => chat.Id));
                cursor = page.NextCursor;
            } while (cursor is not null);
            return seen;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(Database, owner);
            Directory.Delete(workspaces, recursive: true);
        }
    }
}
