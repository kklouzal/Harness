using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using static Harness.Server.Tests.ActiveMemoryTestSupport;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// What a person is offered beside the results that have every typed word: related messages and related Wiki pages. Found by
/// meaning and by any of the words, by words alone without a provider, and never what the search itself would not show.
/// </summary>
public sealed class RelatedSearchPostgreSqlTests : IAsyncLifetime
{
    private readonly PrivatePostgresSchema _schema = new();
    private CurrentUser _user = null!;
    private Guid _agent, _otherAgent;
    private Services _services = null!;
    private ProviderConfig _provider = null!;
    private DatabaseApplicationFactory _factory = null!;
    private HttpClient _client = null!;
    private string Cs => _schema.ConnectionString;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _schema.InitializeAsync();
        if (Cs.Length == 0) return;
        _user = await UserAsync();
        await ConfigureAsync(Cs, reranker: false);
        _services = Create(Cs);
        _provider = (await _services.Registry.GetDefaultEmbeddingAsync(_user.Id, CancellationToken.None))!;
        (_agent, _otherAgent) = (await AgentAsync(_user.Id, "Nova"), await AgentAsync(_user.Id, "Echo"));
        _factory = new DatabaseApplicationFactory(Cs, _user, configureServices: services =>
        {
            services.RemoveAll<MemoryStore>();
            services.AddSingleton(_services.Store);
        });
        _client = _factory.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private Task<CurrentUser> UserAsync() => TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, $"related-{Guid.NewGuid():N}", "Related"));

    private async Task<Guid> AgentAsync(Guid owner, string name)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(Cs, "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, @name, 'Prompt')", ("id", id), ("owner", owner), ("name", name));
        return id;
    }

    private async Task<Guid> ConversationAsync(string title, Guid? agent = null, Guid? owner = null)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(Cs, "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, @title)",
            ("id", id), ("owner", owner ?? _user.Id), ("agent", agent ?? _agent), ("title", title));
        return id;
    }

    // A message in a run of its own, indexed as the worker would: by the vector of its text, or of what the text means.
    private async Task<Guid> MessageAsync(Guid conversation, string text, string? meaning = null, string at = "2026-05-04T12:30:00Z", string role = "assistant")
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(Cs, """
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at, request_id)
                SELECT @id, owner_user_id, id, 'succeeded', clock_timestamp(), @id::text FROM conversations WHERE id=@conversation;
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                SELECT @id, owner_user_id, id, @id, 1, @role, @text, @at::timestamptz FROM conversations WHERE id=@conversation;
            DELETE FROM memory_index_jobs WHERE source_message_id=@id;
            INSERT INTO agent_memories (memory_id, owner_user_id, agent_id, conversation_id, source_message_id, role, content, content_hash,
                embedding, embedding_provider, embedding_model, embedding_dimensions, index_version, created_at, embedding_provider_fingerprint)
                SELECT gen_random_uuid(), c.owner_user_id, c.agent_id, c.id, @id, @role, @text, sha256(convert_to(@text, 'UTF8')),
                    @embedding::public.vector, @provider, @model, @dimensions, @version, @at::timestamptz, @fingerprint
                FROM conversations c WHERE c.id=@conversation;
            """, ("id", id), ("conversation", conversation), ("role", role), ("text", text), ("at", at),
            ("embedding", MemoryStore.ToVectorLiteral(Embedding.Vector(EmbeddingTaskFormats.Document(_provider, null, meaning ?? text)))),
            ("provider", _provider.Id.ToString("D")), ("model", _provider.Model), ("dimensions", Dimensions),
            ("version", AttachmentIndexProjection.Version), ("fingerprint", EmbeddingIndexProfile.Fingerprint(_provider)));
        return id;
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await _client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        return document.RootElement.Clone();
    }

    private static Guid[] Messages(JsonElement hits) => [.. hits.EnumerateArray().Select(hit => hit.GetProperty("messageId").GetGuid())];

    private async Task<Guid[]> SearchAsync(string query) => Messages(await GetAsync("/api/conversations/message-search?q=" + Uri.EscapeDataString(query)));

    private Task<JsonElement> RelatedAsync(string query, params Guid[] shown) =>
        GetAsync("/api/conversations/message-search/related?q=" + Uri.EscapeDataString(query) + string.Concat(shown.Select(id => $"&shown={id}")));

    [PostgreSqlFact]
    public async Task RelatedMessagesAreFoundByAnyWordAndByMeaningAndByWordsAloneWithoutAProvider()
    {
        var (workshop, kitchen) = (await ConversationAsync("Workshop"), await ConversationAsync("Kitchen", _otherAgent));
        var answer = await MessageAsync(workshop, "For the greenhouse pump take fuse F7.");
        var meaning = await MessageAsync(kitchen, "Ours blew again last night.", meaning: "fuse greenhouse pump broken");
        var common = await MessageAsync(kitchen, "The pump of the dishwasher is loud.");
        await MessageAsync(kitchen, "Bread rises for two hours.");
        const string question = "broken greenhouse pump, which fuse?";

        // The search itself wants every word, and never asks the provider.
        Assert.Empty(await SearchAsync(question));
        Assert.Equal(0, _services.Embedding.Calls);

        var found = await RelatedAsync(question);
        Assert.Equal(1, _services.Embedding.Calls);
        Assert.Equal(answer, Messages(found)[0]);
        Assert.Contains(meaning, Messages(found));
        var hit = found[0];
        Assert.Equal(("Workshop", "Nova", "assistant", answer), (hit.GetProperty("title").GetString(), hit.GetProperty("agentName").GetString(),
            hit.GetProperty("role").GetString(), hit.GetProperty("runId").GetGuid()));
        Assert.Equal("For the greenhouse pump take fuse F7.", hit.GetProperty("snippet").GetString());

        // No provider: the same request by the words, a rare one before a common one, and no error.
        _services.Embedding.Failure = new HttpRequestException("The stand-in embedding service is down.");
        Assert.Equal([answer, common], Messages(await RelatedAsync(question)));
        // One that does not answer is not waited for.
        _services.Embedding.Failure = null;
        _services.Embedding.Delay = TimeSpan.FromMinutes(5);
        Assert.Equal([answer, common], Messages(await RelatedAsync(question)));
        // Only punctuation: nothing to look for, and nothing asked.
        var calls = _services.Embedding.Calls;
        Assert.Empty(Messages(await RelatedAsync("?!")));
        Assert.Equal(calls, _services.Embedding.Calls);

        foreach (var invalid in new[] { "?q=", "?q=" + new string('a', 101), "?q=pump" + string.Concat(Enumerable.Repeat($"&shown={Guid.NewGuid()}", 51)), "?q=pump&shown=one" })
        {
            using var refused = await _client.GetAsync("/api/conversations/message-search/related" + invalid, Token);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
    }

    [PostgreSqlFact]
    public async Task RelatedMessagesShowNoTextTwiceAndFewOfOneConversation()
    {
        var long1 = await ConversationAsync("Long");
        var inLong = new List<Guid>();
        for (var index = 0; index < 5; index++) inLong.Add(await MessageAsync(long1, $"Greenhouse pump, attempt {index}."));
        var others = new List<Guid>();
        for (var index = 0; index < 8; index++) others.Add(await MessageAsync(await ConversationAsync("Short"), $"Note {index} on the greenhouse pump."));
        var twin = await MessageAsync(await ConversationAsync("Twin"), "note 0 on the  greenhouse pump.");
        foreach (var down in new[] { false, true })
        {
            _services.Embedding.Failure = down ? new HttpRequestException("down") : null;
            var all = Messages(await RelatedAsync("greenhouse pump leaks"));
            Assert.Equal(ConversationRelatedMessages.MaximumRows, all.Length);
            Assert.Equal(all.Length, all.Distinct().Count());
            Assert.InRange(all.Count(inLong.Contains), 0, ConversationRelatedMessages.MaximumPerConversation);
            Assert.False(all.Contains(others[0]) && all.Contains(twin));
            // What the page lists already is left out, its text too, and takes no place.
            Guid[] shown = [others[0], .. inLong];
            var rest = Messages(await RelatedAsync("greenhouse pump leaks", shown));
            Assert.Equal(others.Skip(1).Order(), rest.Order());
        }
    }

    [PostgreSqlFact]
    public async Task ATextThatItsConversationHasNoPlaceForIsShownFromAnother()
    {
        _services.Embedding.Failure = new HttpRequestException("down");
        var elsewhere = await MessageAsync(await ConversationAsync("Elsewhere"), "Cellar fan, attempt 0.", at: "2026-05-04T11:00:00Z");
        var full = await ConversationAsync("Full");
        var inFull = new List<Guid>();
        for (var index = 0; index <= ConversationRelatedMessages.MaximumPerConversation; index++) inFull.Add(await MessageAsync(full, $"Cellar fan, attempt {index}.", at: $"2026-05-04T12:0{index}:00Z"));
        var related = Messages(await RelatedAsync("cellar fan noise"));
        Assert.Equal([.. inFull.Skip(1).Reverse(), elsewhere], related);
    }

    [PostgreSqlFact]
    public async Task RelatedMessagesNeverShowWhatTheSearchWouldNot()
    {
        const string text = "The greenhouse pump has fuse F7.";
        var visible = await ConversationAsync("Visible");
        var (rewound, runLess, step) = (await MessageAsync(visible, text + " One."), await MessageAsync(visible, text + " Two."), await MessageAsync(visible, text + " Three."));
        var (cron, child) = (await ConversationAsync("Scheduled"), await ConversationAsync("Subagent"));
        await MessageAsync(cron, text + " Four.");
        await MessageAsync(child, text + " Five.");
        var stranger = (await UserAsync()).Id;
        var strangers = await MessageAsync(await ConversationAsync("Private", await AgentAsync(stranger, "Theirs"), stranger), text + " Six.");
        var edited = await MessageAsync(visible, "Something else by now.", meaning: text);
        var found = await MessageAsync(visible, text);
        await ExecuteAsync(Cs, """
            UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@rewound;
            UPDATE messages SET run_id=NULL, run_sequence=NULL, transcript_hidden_by=gen_random_uuid() WHERE id=@run_less;
            UPDATE runs SET visible_through_sequence=0 WHERE id=@step;
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, next_run_at)
                VALUES (gen_random_uuid(), @owner, @agent, @cron, 'p', 3600, 60, clock_timestamp()+interval '1 hour');
            INSERT INTO team_members (id, owner_user_id, team_conversation_id, parent_conversation_id, conversation_id, handle, title)
                VALUES (gen_random_uuid(), @owner, @parent, @parent, @child, 'task-1', 'Child');
            INSERT INTO memory_index_jobs (source_message_id) VALUES (@edited) ON CONFLICT DO NOTHING;
            """, ("rewound", rewound), ("run_less", runLess), ("step", step), ("owner", _user.Id), ("agent", _agent), ("cron", cron), ("parent", visible),
            ("child", child), ("edited", edited));
        // A branch's copy is found only when its original is not: also when a step back took that away.
        await ExecuteAsync(Cs, "UPDATE messages SET copied_from_id=@original WHERE id=@found", ("original", step), ("found", found));
        Assert.Equal([found], await SearchAsync("fuse greenhouse pump"));

        foreach (var down in new[] { false, true })
        {
            _services.Embedding.Failure = down ? new HttpRequestException("down") : null;
            Assert.Equal([found], Messages(await RelatedAsync("which fuse has the greenhouse pump")));
            // A message of another account named as shown is not read either.
            Assert.Equal([found], Messages(await RelatedAsync("which fuse has the greenhouse pump", strangers)));
        }
    }

    [PostgreSqlFact]
    public async Task WikiSearchWantsEveryWordInAnyOrderAndOffersRelatedPagesByMeaningOrWords()
    {
        var wiki = new MemoryWikiStore(Cs);
        async Task<Guid> PageAsync(string path, string title, string text, Guid? agent = null) =>
            (await wiki.UpsertAsync(_user.Id, agent ?? _agent, path, title, text, Token)).Id;
        var garden = await PageAsync("home/garden", "Greenhouse", "The pump of the pond runs at six. Fuse F7_a.");
        var cellar = await PageAsync("home/cellar", "Cellar", "The cellar pump starts by itself.");
        var car = await PageAsync("home/car", "Car", "The fuel gauge shows 50% too much.");
        var forgotten = await PageAsync("home/boat", "Boat", "The bilge pump needs a check.");
        var theirs = await PageAsync("home/garden", "Greenhouse", "Another agent's greenhouse pump.", _otherAgent);
        await ExecuteAsync(Cs, "INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id) VALUES (@owner, @agent, @id, @id)",
            ("owner", _user.Id), ("agent", _agent), ("id", forgotten));
        await IndexPassagesAsync(_services.Store);
        var calls = _services.Embedding.Calls;
        async Task<Guid[]> ListAsync(string route, string query)
        {
            var found = await GetAsync($"/api/agents/{_agent}/memory-wiki{route}?query={Uri.EscapeDataString(query)}");
            return [.. (route.Length == 0 ? found : found.GetProperty("pages")).EnumerateArray().Select(page => page.GetProperty("id").GetGuid())];
        }

        // Title, path and text together, in any order; what is typed stays literal. Both lists of pages, and no provider.
        foreach (var route in new[] { "", "/directory" })
        {
            Assert.Equal([garden], await ListAsync(route, "pond HOME/ greenhouse"));
            Assert.Empty(await ListAsync(route, "greenhouse cellar"));
            Assert.Equal([car], await ListAsync(route, "% fuel"));
            Assert.Equal([garden], await ListAsync(route, "_ f7"));
            Assert.Empty(await ListAsync(route, @"fuel \"));
            Assert.Equal(3, (await ListAsync(route, "  pump ")).Length);
        }
        Assert.Equal(calls, _services.Embedding.Calls);

        // Related: nearest first, without the pages that have every word, forgotten ones and another agent's.
        Assert.Equal([garden, cellar], (await ListAsync("/related", "greenhouse pump broken"))[..2]);
        Assert.Equal(calls + 1, _services.Embedding.Calls);
        Assert.DoesNotContain(garden, await ListAsync("/related", "greenhouse pump"));
        Assert.DoesNotContain(forgotten, await ListAsync("/related", "bilge pump broken"));
        Assert.DoesNotContain(theirs, await ListAsync("/related", "another greenhouse"));
        _services.Embedding.Failure = new HttpRequestException("down");
        Assert.Equal([garden, cellar], (await ListAsync("/related", "greenhouse pump broken")));
        Assert.Empty(await ListAsync("/related", "nothing of this kind"));

        var page = (await GetAsync($"/api/agents/{_agent}/memory-wiki/related?query=greenhouse%20broken")).GetProperty("pages")[0];
        Assert.Equal(("home/garden", "Greenhouse"), (page.GetProperty("path").GetString(), page.GetProperty("title").GetString()));
        foreach (var (path, status) in new[] { ($"{Guid.NewGuid()}/memory-wiki/related?query=pump", HttpStatusCode.NotFound),
            ($"{_agent}/memory-wiki/related", HttpStatusCode.BadRequest), ($"{_agent}/memory-wiki/related?query=%20", HttpStatusCode.BadRequest) })
        {
            using var refused = await _client.GetAsync("/api/agents/" + path, Token);
            Assert.Equal(status, refused.StatusCode);
        }
    }
}
