using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// The search by words goes around row-level security through a definer function (MessageWordSearch): it must return only the
/// current owner's messages, whatever it is asked, and use the text index as the serving role, which no plain query can.
/// </summary>
public sealed class MessageWordSearchPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private string Cs => schema.ConnectionString;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Account(CurrentUser User, Guid Agent, Guid Conversation)
    {
        internal Guid Id => User.Id;
    }

    private async Task<Account> AccountAsync(string name)
    {
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, $"words-{Guid.NewGuid():N}", name), Token);
        var agent = Guid.NewGuid();
        await ExecuteAsync(Cs, "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Nova', 'Prompt')", ("agent", agent), ("owner", user.Id));
        return new(user, agent, await ConversationAsync(user.Id, agent));
    }

    private async Task<Guid> ConversationAsync(Guid owner, Guid agent)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(Cs, "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, 'Garden')", ("id", id), ("owner", owner), ("agent", agent));
        return id;
    }

    // Messages with this text, one per minute; the last is the newest.
    private async Task<Guid[]> MessagesAsync(Account account, Guid conversation, string text, int count = 1, string from = "2026-05-01")
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await ExecuteAsync(Cs, """
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            SELECT item.id, @owner, @conversation, 'user', @text, @from::timestamptz + make_interval(mins => item.number::integer)
            FROM unnest(@ids) WITH ORDINALITY item(id, number)
            """, ("ids", ids), ("owner", account.Id), ("conversation", conversation), ("text", text), ("from", from));
        return ids;
    }

    private static async Task<List<(int Search, Guid Message)>> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string[] searches,
        Guid[] conversations, int newest = 10)
    {
        await using var command = new NpgsqlCommand("SELECT search, message_id FROM harness_find_messages(@searches, @conversations, @newest)", connection, transaction);
        command.Parameters.AddWithValue("searches", searches);
        command.Parameters.AddWithValue("conversations", conversations);
        command.Parameters.AddWithValue("newest", newest);
        var found = new List<(int, Guid)>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token)) found.Add((reader.GetInt32(0), reader.GetGuid(1)));
        return found;
    }

    private async Task<List<(int Search, Guid Message)>> FindAsAsync(Guid owner, string[] searches, Guid[] conversations, int newest = 10)
    {
        await using var scope = await OwnerDb.BeginAsync(schema.RuntimeConnectionString, owner, Token);
        return await FindAsync(scope.Connection, scope.Transaction, searches, conversations, newest);
    }

    [PostgreSqlFact]
    public async Task OnlyTheCurrentOwnersMessagesAreEverFound()
    {
        var (alice, bob) = (await AccountAsync("Alice"), await AccountAsync("Bob"));
        var hers = Assert.Single(await MessagesAsync(alice, alice.Conversation, "The greenhouse pump has fuse F7."));
        var his = Assert.Single(await MessagesAsync(bob, bob.Conversation, "The greenhouse pump has fuse F9."));
        Guid[] both = [alice.Conversation, bob.Conversation];
        string[] searches = ["greenhouse*", "pump", "f9"];

        // The same words, and the other account's conversation asked for by its ID.
        Assert.Equal([(1, hers), (2, hers)], await FindAsAsync(alice.Id, searches, both));
        Assert.Equal([(1, his), (2, his), (3, his)], await FindAsAsync(bob.Id, searches, both));
        Assert.Empty(await FindAsAsync(alice.Id, searches, [bob.Conversation]));
        Assert.Empty(await FindAsAsync(Guid.NewGuid(), searches, both));

        // No owner set, and the instance context inside an owner's transaction.
        await using (var connection = new NpgsqlConnection(schema.RuntimeConnectionString))
        {
            await connection.OpenAsync(Token);
            Assert.Empty(await FindAsync(connection, null, searches, both));
        }
        await using (var scope = await OwnerDb.BeginAsync(schema.RuntimeConnectionString, alice.Id, Token))
        {
            await scope.UseInstanceContextAsync(Token);
            Assert.Empty(await FindAsync(scope.Connection, scope.Transaction, searches, both));
            await scope.UseOwnerContextAsync(Token);
            Assert.Equal(2, (await FindAsync(scope.Connection, scope.Transaction, searches, both)).Count);
        }

        // Both callers: the web's search box, and memory_search, whose agent is another account's.
        async Task<Guid[]> BoxAsync(Account account)
        {
            await using var factory = new DatabaseApplicationFactory(Cs, account.User);
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/api/conversations/message-search?q=greenhouse", Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var hits = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
            return [.. hits.RootElement.EnumerateArray().Select(hit => hit.GetProperty("messageId").GetGuid())];
        }
        Assert.Equal([hers], await BoxAsync(alice));
        Assert.Equal([his], await BoxAsync(bob));
        var store = ActiveMemoryTestSupport.Create(Cs).Store;
        async Task<Guid[]> WordsAsync(Guid owner, Guid agent) =>
            [.. (await store.SearchWordsAsync(owner, agent, RecallWords.Parse("greenhouse pump"), 6, null, Token)).Messages.Select(message => message.Id)];
        Assert.Equal([hers], await WordsAsync(alice.Id, alice.Agent));
        Assert.Empty(await WordsAsync(alice.Id, bob.Agent));
        Assert.Empty(await WordsAsync(bob.Id, alice.Agent));
    }

    [PostgreSqlFact]
    public async Task ALimitKeepsTheNewestAndNeverHidesAnAskedConversation()
    {
        var alice = await AccountAsync("Alice");
        var old = Assert.Single(await MessagesAsync(alice, alice.Conversation, "The compost bin is full.", from: "2026-01-01"));
        var busy = await ConversationAsync(alice.Id, alice.Agent);
        var newer = await MessagesAsync(alice, busy, "Compost checked.", MessageWordSearch.MaximumMessages + 100);

        // The 2,100 newer matches of a conversation that was not asked for take no place.
        Assert.Equal([(1, old)], await FindAsAsync(alice.Id, ["compost"], [alice.Conversation], newest: 1));
        Assert.Equal(newer.Reverse().Take(3), (await FindAsAsync(alice.Id, ["compost"], [busy, alice.Conversation], newest: 3)).Select(hit => hit.Message));

        // Bounds of the function itself, whatever is asked: messages per search, searches, words, forms and their length.
        Assert.Equal(newer.Reverse().Take(MessageWordSearch.MaximumMessages),
            (await FindAsAsync(alice.Id, ["compost"], [busy, alice.Conversation], newest: int.MaxValue)).Select(hit => hit.Message));
        Assert.Empty(await FindAsAsync(alice.Id, ["compost"], [alice.Conversation], newest: -1));
        Assert.Equal(Enumerable.Range(1, MessageWordSearch.MaximumSearches),
            (await FindAsAsync(alice.Id, [.. Enumerable.Repeat("compost", MessageWordSearch.MaximumSearches + 5)], [alice.Conversation])).Select(hit => hit.Search).Order());
        Assert.Single(await FindAsAsync(alice.Id, [MessageWordSearch.All(Enumerable.Repeat("compost", MessageWordSearch.MaximumWords))], [alice.Conversation]));
        Assert.Empty(await FindAsAsync(alice.Id, [MessageWordSearch.All(Enumerable.Repeat("compost", MessageWordSearch.MaximumWords + 1)),
            "compost\tbin\tfull", MessageWordSearch.Either("compost", new string('x', MessageWordSearch.MaximumPartLength + 1)),
            MessageWordSearch.Together(Enumerable.Repeat("compost", MessageWordSearch.MaximumWords + 1))], [alice.Conversation]));
    }

    [PostgreSqlFact]
    public async Task NothingInAWordIsAnOperatorAndNoTextFails()
    {
        var alice = await AccountAsync("Alice");
        var message = Assert.Single(await MessagesAsync(alice, alice.Conversation, @"Path C:\temp\new, it's in docker-compose.yml; policies apply."));

        // Punctuation says nothing, as in the text itself.
        foreach (var found in new[] { "docker-compose.yml", "docker*", "it's", @"c:\temp*", "policy\tpolicies", "polic* docker*", "DOCKER*", "path*\npolicies\tzinc", "zinc\npath*\tpolicies", "docker:*", "policies <-> apply" })
            Assert.Equal([(1, message)], await FindAsAsync(alice.Id, [found], [alice.Conversation]));
        foreach (var other in new[] { "", " ", "\t", "*", "'", @"\", "!docker", "docker*  policies", "zinc|docker-compose.yml", "zinc | policies", "zinc\npolicies\tzinc", "policies\n", "\n", "!zinc", "docker & policies",
            "(", "(:*)", "<->", "'':*", @"\'*", "&", "&&&*", "docker:ABCD*", new string('\'', 200), new string('\\', 200), new string('漢', 256) })
            Assert.Empty(await FindAsAsync(alice.Id, [other], [alice.Conversation]));
    }

    [PostgreSqlFact]
    public async Task TheServingRoleReadsTheTextIndexAndNeverTheWholeTable()
    {
        var alice = await AccountAsync("Alice");
        await MessagesAsync(alice, alice.Conversation, "Watering plan for the tomatoes and the beans.", 3_000);
        var rare = Assert.Single(await MessagesAsync(alice, alice.Conversation, "The orchid moved to the bathroom.", from: "2026-01-01"));

        // A rare word, a common one, and both; also while the planner knows nothing about the table yet.
        foreach (var analyzed in new[] { false, true })
        {
            if (analyzed) await ExecuteAsync(Cs, "ANALYZE messages; ANALYZE conversations;");
            await using var owned = await OwnerDb.BeginAsync(schema.RuntimeConnectionString, alice.Id, Token);
            var before = await ScansAsync(owned);
            var found = await FindAsync(owned.Connection, owned.Transaction, ["orchid*", "tomatoes", "orchid* tomatoes"], [alice.Conversation], MessageWordSearch.MaximumMessages);
            Assert.Equal((1, rare), found[0]);
            Assert.Equal(MessageWordSearch.MaximumMessages, found.Count(hit => hit.Search == 2));
            Assert.DoesNotContain(found, hit => hit.Search == 3);
            var after = await ScansAsync(owned);
            Assert.Equal((3, 0), (after.Text - before.Text, after.Other - before.Other));
        }

        // The searches of the application go that way.
        await using var scope = await OwnerDb.BeginAsync(schema.RuntimeConnectionString, alice.Id, Token);
        async Task<(int Rows, long Text)> RunAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            command.Parameters.AddWithValue("in_context", Array.Empty<Guid>());
            command.Parameters.Add("current_run", NpgsqlTypes.NpgsqlDbType.Uuid).Value = DBNull.Value;
            command.Parameters.AddWithValue("loaded_through", -1);
            var before = await ScansAsync(scope);
            var rows = 0;
            await using (var reader = await command.ExecuteReaderAsync(Token))
                while (await reader.ReadAsync(Token)) rows++;
            return (rows, (await ScansAsync(scope)).Text - before.Text);
        }
        Assert.Equal((1, 2), await RunAsync(MemoryStore.WordSearchSql, ("owner_user_id", alice.Id), ("agent_id", alice.Agent), ("searches", new[] { "orchid*", "orchid*" })));
        Assert.Equal((1, 1), await RunAsync(ConversationMessageSearch.SearchSql, ("owner", alice.Id), ("search", "orchid*"), ("limit", 20)));
        Assert.Equal((1, 2), await RunAsync(ConversationRelatedMessages.WordsSql, ("owner", alice.Id), ("searches", new[] { "orchid*", "orchid*" }), ("candidates", 40)));

        // Times the text index was read, and the table by any other way.
        static async Task<(long Text, long Other)> ScansAsync(OwnerTransaction owned)
        {
            await using var command = new NpgsqlCommand("""
                SELECT pg_stat_get_xact_numscans('messages_content_search_idx'::regclass),
                       pg_stat_get_xact_numscans('messages'::regclass) + (SELECT sum(pg_stat_get_xact_numscans(indexrelid)) FROM pg_index
                           WHERE indrelid='messages'::regclass AND indexrelid <> 'messages_content_search_idx'::regclass)
                """, owned.Connection, owned.Transaction);
            await using var reader = await command.ExecuteReaderAsync(Token);
            await reader.ReadAsync(Token);
            return (reader.GetInt64(0), (long)reader.GetDecimal(1));
        }
    }

    [PostgreSqlFact]
    public async Task TheSearchBoxSaysWhenTheSearchTookTooLong()
    {
        var alice = await AccountAsync("Alice");
        await using var factory = new DatabaseApplicationFactory(Cs, alice.User);
        using var client = factory.CreateClient();
        await using var connection = new NpgsqlConnection(Cs);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using (var hold = new NpgsqlCommand("LOCK TABLE messages IN ACCESS EXCLUSIVE MODE", connection, transaction)) await hold.ExecuteNonQueryAsync(Token);

        using var response = await client.GetAsync("/api/conversations/message-search?q=greenhouse", Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("took too long", await response.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }
}
