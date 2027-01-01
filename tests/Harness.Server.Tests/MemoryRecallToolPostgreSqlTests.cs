using System.Text.Json;
using Npgsql;
using Xunit;
using static Harness.Server.Tests.ActiveMemoryTestSupport;

namespace Harness.Server.Tests;

/// <summary>memory_search and memory_get over real rows: what is found, from whom, and what stays out.</summary>
public sealed class MemoryRecallToolPostgreSqlTests
{
    private sealed class Scene : IAsyncDisposable
    {
        private readonly PrivatePostgresSchema _schema = new();
        private ProviderConfig _provider = null!;
        internal Services Services = null!;
        internal Providers Providers = null!;
        internal Guid Owner, Agent, Conversation;
        internal string Cs => _schema.ConnectionString;

        internal static async Task<Scene> CreateAsync(bool reranker = false, ProviderOutageTracker? outages = null)
        {
            var scene = new Scene();
            await scene._schema.InitializeAsync();
            scene.Owner = await scene.OwnerAsync();
            scene.Providers = await ConfigureAsync(scene.Cs, reranker);
            scene.Services = Create(scene.Cs, outages);
            scene._provider = (await scene.Services.Registry.GetDefaultEmbeddingAsync(scene.Owner, CancellationToken.None))!;
            scene.Agent = await scene.AgentAsync(scene.Owner);
            scene.Conversation = await scene.ConversationAsync("Now");
            return scene;
        }

        public ValueTask DisposeAsync() => _schema.DisposeAsync();

        internal async Task<Guid> OwnerAsync() =>
            (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(Cs, $"recall-{Guid.NewGuid():N}", "Recall"))).Id;

        internal Task<Guid> AgentAsync(Guid owner) => ScalarAsync<Guid>(
            "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (gen_random_uuid(), @owner, 'Agent', 'Prompt') RETURNING id", ("owner", owner));

        internal Task<Guid> ConversationAsync(string title, Guid? agent = null, Guid? owner = null) => ScalarAsync<Guid>(
            "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (gen_random_uuid(), @owner, @agent, @title) RETURNING id",
            ("owner", owner ?? Owner), ("agent", agent ?? Agent), ("title", title));

        /// <summary>A stored message; indexed for the search by meaning, as the index worker would, unless told otherwise.</summary>
        internal async Task<Guid> MessageAsync(string text, Guid? conversation = null, string role = "user", Guid? run = null, int sequence = 0,
            string at = "2026-05-04T12:30:00Z", bool indexed = true)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                SELECT @id, owner_user_id, id, @run, CASE WHEN @run IS NULL THEN NULL ELSE @sequence END, @role, @text, @at::timestamptz
                FROM conversations WHERE id=@conversation;
                DELETE FROM memory_index_jobs WHERE source_message_id=@id;
                INSERT INTO agent_memories (memory_id, owner_user_id, agent_id, conversation_id, source_message_id, role, content, content_hash,
                    embedding, embedding_provider, embedding_model, embedding_dimensions, index_version, created_at, embedding_provider_fingerprint)
                SELECT gen_random_uuid(), c.owner_user_id, c.agent_id, c.id, @id, @role, @text, sha256(convert_to(@text, 'UTF8')),
                    @embedding::public.vector, @provider, @model, @dimensions, @version, @at::timestamptz, @fingerprint
                FROM conversations c WHERE c.id=@conversation AND @indexed;
                """, ("id", id), ("conversation", conversation ?? Conversation), ("run", run ?? (object)DBNull.Value), ("sequence", sequence), ("role", role),
                ("text", text), ("at", at), ("indexed", indexed),
                ("embedding", MemoryStore.ToVectorLiteral(Embedding.Vector(EmbeddingTaskFormats.Document(_provider, null, text)))),
                ("provider", _provider.Id.ToString("D")), ("model", _provider.Model), ("dimensions", Dimensions),
                ("version", AttachmentIndexProjection.Version), ("fingerprint", EmbeddingIndexProfile.Fingerprint(_provider)));
            return id;
        }

        internal Task<Guid> RunAsync(Guid conversation, bool multiUser = false, string? requestId = null) => ScalarAsync<Guid>("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at, multi_user_channel, request_id)
            VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded', clock_timestamp(), @multi, COALESCE(@request, gen_random_uuid()::text)) RETURNING id
            """, ("owner", Owner), ("conversation", conversation), ("multi", multiUser), ("request", requestId ?? (object)DBNull.Value));

        internal MemoryRecallTool Tool(Guid? agent = null, Guid? owner = null) => new(owner ?? Owner, agent ?? Agent, Conversation,
            new MemoryWikiStore(Cs), new MemoryEditQueue(Cs), Services.Store, null);

        internal async Task<JsonElement> SearchAsync(string query, int limit = MemoryTools.DefaultSearchLimit, bool embeddings = true,
            MessagesInContext? inContext = null, Guid? agent = null)
        {
            Services.Embedding.Failure = embeddings ? null : new HttpRequestException("The stand-in embedding service is down.");
            using var result = JsonDocument.Parse(await Tool(agent).SearchAsync(new(query, limit), Guid.NewGuid(), inContext, CancellationToken.None));
            return result.RootElement.Clone();
        }

        internal async Task<JsonElement> GetAsync(string id, Guid? agent = null)
        {
            using var result = JsonDocument.Parse(await Tool(agent).GetAsync(new("memory", Guid.Parse(id["memory:".Length..])), CancellationToken.None));
            return result.RootElement.Clone();
        }

        internal async Task ExecuteAsync(string sql, params (string, object)[] values) => await ScalarAsync<object?>(sql, values);

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] values)
        {
            await using var connection = new NpgsqlConnection(Cs);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in values)
                if (value is DBNull) command.Parameters.Add(name, name == "run" ? NpgsqlTypes.NpgsqlDbType.Uuid : NpgsqlTypes.NpgsqlDbType.Text).Value = value;
                else command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync())!;
        }
    }

    private static string[] Snippets(JsonElement result) =>
        [.. result.GetProperty("results").EnumerateArray().Select(hit => hit.GetProperty("snippet").GetString()!)];

    private static JsonElement Hit(JsonElement result, string containing) =>
        Assert.Single(result.GetProperty("results").EnumerateArray(), hit => hit.GetProperty("snippet").GetString()!.Contains(containing, StringComparison.Ordinal));

    [PostgreSqlFact]
    public async Task PagesThatOnlyTouchTheTopicNoLongerHideTheMessageThatAnswers()
    {
        await using var scene = await Scene.CreateAsync();
        var wiki = new MemoryWikiStore(scene.Cs);
        foreach (var (path, text) in new[] { ("home/garden", "The garden pump runs at six."), ("home/heating", "The heating pump is loud."),
            ("home/pond", "The pond pump is new."), ("home/cellar", "The cellar pump starts by itself."), ("home/car", "The fuel pump was replaced."),
            ("home/boat", "The bilge pump needs a check."), ("home/pool", "The pool pump runs at night.") })
            await wiki.UpsertAsync(scene.Owner, scene.Agent, path, path[5..], text);
        await IndexPassagesAsync(scene.Services.Store);
        var workshop = await scene.ConversationAsync("Workshop");
        await scene.MessageAsync("Which fuse fits the greenhouse pump?", workshop, at: "2026-05-04T12:29:00Z");
        await scene.MessageAsync("For the greenhouse pump use fuse F7.", workshop, "assistant");

        foreach (var embeddings in new[] { true, false })
        {
            var result = await scene.SearchAsync("fuse of the greenhouse pump", embeddings: embeddings);
            Assert.Equal(6, Snippets(result).Length);
            // Both messages are there, before the pages that only share the word pump.
            Assert.All(Snippets(result)[..2], snippet => Assert.Contains("greenhouse", snippet, StringComparison.Ordinal));
            var answer = Hit(result, "F7");
            Assert.Equal(["id", "when", "from", "conversation", "snippet"], answer.EnumerateObject().Select(property => property.Name));
            Assert.Equal("agent", answer.GetProperty("from").GetString());
            Assert.Equal("Workshop", answer.GetProperty("conversation").GetString());
            Assert.Equal(RuntimeContextStatusService.LocalDateTime(new DateTimeOffset(2026, 5, 4, 12, 30, 0, TimeSpan.Zero), InstanceTimeZone.Current),
                answer.GetProperty("when").GetString());
            var page = result.GetProperty("results").EnumerateArray().First(hit => !hit.TryGetProperty("from", out _));
            Assert.Equal(["id", "updated", "snippet"], page.EnumerateObject().Select(property => property.Name));
            Assert.Equal(!embeddings, result.TryGetProperty("note", out var note));
            if (!embeddings) Assert.Equal("Search by meaning is temporarily unavailable: the embedding service is unreachable or busy. " +
                "Everything was searched by words only: try other words before concluding that nothing is known.", note.GetString());
        }
        // One result: the best hit wins.
        Assert.Contains("greenhouse", Assert.Single(Snippets(await scene.SearchAsync("fuse of the greenhouse pump", 1))), StringComparison.Ordinal);
    }

    // A page or a request that has no vector yet is unknown to the search by meaning, not far from the question.
    [PostgreSqlFact]
    public async Task WhatWasSavedJustNowIsFoundAndAWeakMatchHidesNothing()
    {
        await using var scene = await Scene.CreateAsync();
        var (wiki, requests) = (new MemoryWikiStore(scene.Cs), new MemoryEditQueue(scene.Cs));
        async Task Page(string path, string text) => await wiki.UpsertAsync(scene.Owner, scene.Agent, path, path[5..], text);
        foreach (var (path, text) in new[] { ("home/garden", "The garden pump runs at six."), ("home/heating", "The heating pump is loud."),
            ("home/pond", "The pond pump is new."), ("home/cellar", "The cellar pump starts by itself."), ("home/car", "The fuel pump was replaced."),
            ("home/boat", "The bilge pump needs a check."), ("home/pool", "The pool pump runs at night."), ("home/shed", "The shed pump has fuse F2.") })
            await Page(path, text);
        await IndexPassagesAsync(scene.Services.Store);
        const string question = "fuse of the greenhouse pump";
        var indexed = Snippets(await scene.SearchAsync(question));
        Assert.Contains("F2", indexed[0], StringComparison.Ordinal);

        // Six that wait and share one common word, one of them long and full of it: the results before them stay, in their order.
        for (var index = 0; index < 5; index++) await requests.EnqueueAsync(scene.Owner, scene.Agent, MemoryEditAction.Remember, $"Pump catalogue {index} is on the desk.");
        await Page("home/diary", string.Join("\n\n", Enumerable.Range(0, 60).Select(index => $"Day {index}: looked at the pump again, and the pump was as the pump always is.")));
        var weak = Snippets(await scene.SearchAsync(question));
        Assert.Equal(6, weak.Length);
        Assert.Equal(indexed[0], weak[0]);
        Assert.Equal(weak.Where(indexed.Contains), indexed.Where(weak.Contains));
        Assert.True(weak.Count(indexed.Contains) >= 4, string.Join(" | ", weak));

        // Two that answer, a page and a request that waits for curation: both stand beside the best that was indexed.
        await Page("home/greenhouse", "The greenhouse pump takes fuse F7.");
        await requests.EnqueueAsync(scene.Owner, scene.Agent, MemoryEditAction.Remember, "Spare fuse for the greenhouse pump: F9, in the blue tin.");
        var strong = Snippets(await scene.SearchAsync(question));
        foreach (var fuse in new[] { "F7", "F9", "F2" }) Assert.Contains(strong[..3], snippet => snippet.Contains(fuse, StringComparison.Ordinal));

        // The same once its passages are written and only their vectors are missing. Active memory, whose thresholds were
        // fitted to its own order, gives such a passage the points of the one list it is in, and reads no waiting text.
        await scene.ExecuteAsync("""
            UPDATE memory_wiki_passages SET embedding=NULL, embedding_fingerprint=NULL, embedding_dimensions=NULL
            WHERE page_id=(SELECT id FROM agent_memory_wiki_pages WHERE path='home/shed')
            """);
        strong = Snippets(await scene.SearchAsync(question));
        // Anywhere among the six: pages that share one word with the question are equal, and their random ids order them.
        foreach (var fuse in new[] { "F7", "F9", "F2" }) Assert.Contains(strong, snippet => snippet.Contains(fuse, StringComparison.Ordinal));
        var active = (await wiki.Recall.SearchAsync(scene.Owner, scene.Agent, ActiveMemoryText.ContentWords(question),
            await scene.Services.Store.EmbedQueryAsync(scene.Owner, question, CancellationToken.None),
            new(Transcripts: true, ExcludeConversation: scene.Conversation, ExplicitRemembers: false, WholePageFallback: false),
            MemoryRecallSearch.ListSize, CancellationToken.None)).Candidates;
        Assert.Equal(8, active.Count);
        var shed = Assert.Single(active, candidate => candidate.Cosine is null);
        Assert.Equal(MemoryRecallSearch.WikiBoost / (MemoryRecallSearch.FusionK + 1), shed.Fused, 12);
        Assert.Equal(shed, active[^1]);
    }

    // Both ways to search read one condition (MemoryStore.RecallableSql), so a message is found by both or by neither.
    [PostgreSqlFact]
    public async Task BothSearchesFindTheSameMessagesAndOnlyThoseTheAgentMayRecall()
    {
        await using var scene = await Scene.CreateAsync();
        const string text = "The harbour lamp stays green";
        async Task<Guid> Said(string what, Guid? agent = null, Guid? owner = null, Guid? run = null, Guid? conversation = null, int sequence = 0) =>
            await scene.MessageAsync($"{text} {what}.", conversation ?? await scene.ConversationAsync(what, agent, owner), sequence == 0 ? "user" : "assistant", run, sequence);
        var plainly = await Said("plainly");
        // A branch's copy: the original is found.
        await scene.ExecuteAsync("UPDATE messages SET copied_from_id=@original WHERE id=@id", ("original", plainly), ("id", await Said("copied")));
        await Said("elsewhere", agent: await scene.AgentAsync(scene.Owner));
        var stranger = await scene.OwnerAsync();
        await Said("abroad", await scene.AgentAsync(stranger), stranger);
        await scene.ExecuteAsync("UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@id", ("id", await Said("rewound")));
        var hidden = await scene.ConversationAsync("Hidden");
        var hiddenRun = await scene.RunAsync(hidden);
        await Said("undone", conversation: hidden, run: hiddenRun);
        await scene.ExecuteAsync("UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@id", ("id", hiddenRun));
        var partly = await scene.ConversationAsync("Partly");
        var partlyRun = await scene.RunAsync(partly);
        await Said("before", conversation: partly, run: partlyRun);
        await Said("afterwards", conversation: partly, run: partlyRun, sequence: 4);
        await scene.ExecuteAsync("UPDATE runs SET visible_through_sequence=2 WHERE id=@id", ("id", partlyRun));
        await scene.ExecuteAsync("INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id) VALUES (@owner, @agent, @id, @id)",
            ("owner", scene.Owner), ("agent", scene.Agent), ("id", await Said("forgotten")));
        await scene.ExecuteAsync("""
            INSERT INTO agent_memory_recall_suppressions (owner_user_id, agent_id, memory_id, request_id)
            SELECT owner_user_id, agent_id, memory_id, memory_id FROM agent_memories WHERE source_message_id=@id
            """, ("id", await Said("withdrawn")));
        var deleted = await scene.ConversationAsync("Deleted");
        await Said("deleted", conversation: deleted);
        await scene.ExecuteAsync("DELETE FROM conversations WHERE id=@id", ("id", deleted));
        // A shared channel without memory lookups: a private chat of the owner finds what was said there (docs/memory.md);
        // a lookup inside the channel is refused before any search.
        var channel = await scene.ConversationAsync("Harbour channel");
        await Said("inshore", conversation: channel, run: await scene.RunAsync(channel, multiUser: true));
        await scene.ExecuteAsync("""
            WITH account AS (INSERT INTO channel_accounts (id, name, type, configuration, enabled, authentication_state)
                VALUES (gen_random_uuid(), 'Channel', 'test', '{}', TRUE, 'not_required') RETURNING id)
            INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name, conversation_kind,
                native_conversation_id, routing_mode, channel_mode, enabled, multi_user)
            SELECT gen_random_uuid(), @owner, account.id, @agent, @conversation, 'Shared', 'group', 'shared', 'single', 'text', TRUE, TRUE FROM account
            """, ("owner", scene.Owner), ("agent", scene.Agent), ("conversation", channel));
        Task<string[]> Refused(Guid conversation) => scene.ScalarAsync<string[]>("SELECT harness_run_tool_exclusions(@owner, @conversation)",
            ("owner", scene.Owner), ("conversation", conversation));
        Assert.Equal(MultiUserMemoryLookups.RetrievalTools.Append(TaskLedgerTool.Name), await Refused(channel));
        Assert.Empty(await Refused(scene.Conversation));

        // The agent's heartbeat: no memory reads its beats (AgentHeartbeat.ConversationSql).
        var heartbeat = await scene.ConversationAsync("Heartbeat");
        await scene.ExecuteAsync("""
            INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds, isolated, next_run_at, kind)
            VALUES (gen_random_uuid(), @owner, @agent, @conversation, 'Look around.', 3600, 600, TRUE, clock_timestamp(), 'heartbeat')
            """, ("owner", scene.Owner), ("agent", scene.Agent), ("conversation", heartbeat));
        await Said("unasked", conversation: heartbeat);

        string[] expected = ["before", "inshore", "plainly"];
        foreach (var embeddings in new[] { true, false })
            Assert.Equal(expected, Snippets(await scene.SearchAsync("harbour lamp green", 12, embeddings))
                .Select(snippet => snippet[(text.Length + 1)..].TrimEnd('.')).Order(StringComparer.Ordinal));
        // The same condition holds for reading one of them by its id.
        foreach (var (what, readable) in new[] { ("plainly", true), ("inshore", true), ("elsewhere", false), ("abroad", false), ("rewound", false),
            ("undone", false), ("afterwards", false), ("forgotten", false), ("withdrawn", false), ("unasked", false), ("copied", false) })
        {
            var id = await scene.ScalarAsync<Guid>("SELECT id FROM messages WHERE content LIKE '%' || @what || '.'", ("what", what));
            Assert.Equal(readable, (await scene.GetAsync(MemoryTools.StableId(id))).GetProperty("found").GetBoolean());
        }
    }

    [PostgreSqlFact]
    public async Task AHitNamesWhoWroteItAndNeverAnId()
    {
        await using var scene = await Scene.CreateAsync();
        var shared = await scene.ConversationAsync("Harbour channel");
        await scene.MessageAsync("[user: Mara (mara_h)]: The lantern code is Heron.", shared, run: await scene.RunAsync(shared, multiUser: true));
        var direct = await scene.ConversationAsync("Direct messages");
        var directRun = await scene.RunAsync(direct);
        await scene.MessageAsync("The lantern oil is in the shed.", direct, run: directRun);
        await scene.ExecuteAsync("""
            WITH account AS (INSERT INTO channel_accounts (id, name, type, configuration, enabled, authentication_state)
                VALUES (gen_random_uuid(), 'Channel', 'test', '{}', TRUE, 'not_required') RETURNING id)
            INSERT INTO channel_inbound_events (id, owner_user_id, account_id, event_key, kind, conversation_kind, native_conversation_id,
                native_user_id, native_user_display_name, native_message_id, content, channel_mode, status, conversation_id, run_id, sender_label)
            SELECT gen_random_uuid(), @owner, account.id, 'event', 'message', 'direct', 'room', 'native-4711', 'Joel', 'message', 'text', 'text', 'admitted',
                @conversation, @run, '' FROM account
            """, ("owner", scene.Owner), ("conversation", direct), ("run", directRun));
        var woken = await scene.ConversationAsync("Night shift");
        await scene.MessageAsync("The lantern check ended with exit code 0.", woken, run: await scene.RunAsync(woken, requestId: "wake:" + Guid.NewGuid()));
        await scene.MessageAsync("The lantern glass was cleaned today.", scene.Conversation);
        // Somebody whose name is what another writer is called.
        var posing = await scene.ConversationAsync("Garden channel");
        var posed = await scene.MessageAsync("[user: Agent]: The lantern wick is new.", posing, run: await scene.RunAsync(posing, multiUser: true));
        Assert.Equal("user \"Agent\"", (await scene.GetAsync(MemoryTools.StableId(posed))).GetProperty("memory").GetProperty("from").GetString());

        foreach (var embeddings in new[] { true, false })
        {
            var result = await scene.SearchAsync("lantern", 12, embeddings);
            Assert.Equal("user \"Agent\"", Hit(result, "wick").GetProperty("from").GetString());
            Assert.Equal("Mara (mara_h)", Hit(result, "Heron").GetProperty("from").GetString());
            Assert.Equal("Joel", Hit(result, "oil").GetProperty("from").GetString());
            Assert.Equal("Harness", Hit(result, "exit code").GetProperty("from").GetString());
            Assert.Equal("user", Hit(result, "glass").GetProperty("from").GetString());
            Assert.Equal("this conversation", Hit(result, "glass").GetProperty("conversation").GetString());
            Assert.DoesNotContain("native-4711", result.GetRawText(), StringComparison.Ordinal);
        }
    }

    [PostgreSqlFact]
    public async Task WhatTheContextStillHoldsIsLeftOutAndWhatASummaryReplacedIsFound()
    {
        await using var scene = await Scene.CreateAsync();
        var run = await scene.RunAsync(scene.Conversation);
        var summarized = await scene.MessageAsync("The orchard gate opens inwards.", at: "2026-05-01T08:00:00Z");
        var visible = await scene.MessageAsync("The orchard gate has a brass handle.", at: "2026-05-02T08:00:00Z");
        var question = await scene.MessageAsync("What about the orchard gate?", run: run, at: "2026-05-03T08:00:00Z");
        await scene.MessageAsync("I will look up the orchard gate.", role: "assistant", run: run, sequence: 3, at: "2026-05-03T08:01:00Z");
        // Asked before, word for word: the question is no answer, what followed it is.
        var earlier = await scene.ConversationAsync("Earlier");
        await scene.MessageAsync("What about the orchard gate?", earlier);
        await scene.MessageAsync("The orchard gate was painted in May.", earlier, "assistant");
        // In a branch the context holds a copy, whose original says nothing new.
        var original = await scene.MessageAsync("The orchard gate squeaks.", earlier);
        var copy = await scene.MessageAsync("What the branch took over.");
        await scene.ExecuteAsync("UPDATE messages SET copied_from_id=@original WHERE id=@id", ("original", original), ("id", copy));
        HarnessDurableMessage Held(Guid id, Guid? runId, int? sequence, string content) => new(id, runId, sequence, "user", content, DateTime.UtcNow);
        var context = new MessagesInContext(run, [Held(visible, null, null, "The orchard gate has a brass handle."),
            Held(question, run, 0, "What about the orchard gate?"), Held(copy, null, null, "What the branch took over.")], []);
        foreach (var embeddings in new[] { true, false })
        {
            Assert.Equal(["The orchard gate opens inwards.", "The orchard gate was painted in May."],
                Snippets(await scene.SearchAsync("orchard gate", 12, embeddings, context)).Order(StringComparer.Ordinal));
            // After a compaction the run's own earlier messages count by what that load kept.
            var compacted = new MessagesInContext(run, [Held(Guid.NewGuid(), run, 5, "Go on.")], []);
            Assert.Contains("I will look up the orchard gate.", Snippets(await scene.SearchAsync("orchard gate", 12, embeddings, compacted)));
        }
        // Only messages in context match: the empty result says so and is no proof that nothing was said.
        var all = await scene.ScalarAsync<Guid[]>("SELECT array_agg(id) FROM messages WHERE owner_user_id=@owner", ("owner", scene.Owner));
        var everything = new MessagesInContext(run, [.. all.Select(id => Held(id, null, null, id.ToString()))], []);
        foreach (var embeddings in new[] { true, false })
        {
            var result = await scene.SearchAsync("orchard gate", 12, embeddings, everything);
            Assert.Empty(Snippets(result));
            Assert.EndsWith(MemoryRecallTool.InContextNote, result.GetProperty("note").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal("The orchard gate opens inwards.", (await scene.GetAsync(MemoryTools.StableId(summarized))).GetProperty("memory").GetProperty("content").GetString());
    }

    [PostgreSqlFact]
    public async Task WithoutEmbeddingsNamesAsWrittenAndRareWordsAreFound()
    {
        await using var scene = await Scene.CreateAsync();
        await new MemoryWikiStore(scene.Cs).UpsertAsync(scene.Owner, scene.Agent, "server/files", "Files", "The proxy is configured in reverse-proxy.toml only.");
        await IndexPassagesAsync(scene.Services.Store);
        // Never indexed: the index worker needs an embedding provider for that.
        async Task Said(string text) => await scene.MessageAsync(text, await scene.ConversationAsync("Server"), indexed: false);
        await Said("I pinned the image in docker-compose.yml yesterday.");
        await Said("The printer has 192.0.2.18 now.");
        await Said("Release 2.4.1 breaks the import.");
        await Said("Release 2.4.10 repairs it.");
        for (var index = 0; index < 12; index++) await Said($"The server works again, attempt {index}: works, works, works, the server works.");
        await Said("The server in the attic is called Heron.");

        Assert.Equal(["I pinned the image in docker-compose.yml yesterday."], Snippets(await scene.SearchAsync("docker-compose.yml", embeddings: false)));
        Assert.Equal(["The printer has 192.0.2.18 now."], Snippets(await scene.SearchAsync("192.0.2.18", embeddings: false)));
        Assert.Equal(["Release 2.4.1 breaks the import."], Snippets(await scene.SearchAsync("2.4.1", embeddings: false)));
        Assert.Contains("reverse-proxy.toml", Assert.Single(Snippets(await scene.SearchAsync("reverse-proxy.toml", embeddings: false))), StringComparison.Ordinal);
        // One rare word is worth more than many uses of common ones, and other forms of a word match.
        Assert.Equal("The server in the attic is called Heron.", Snippets(await scene.SearchAsync("Which server works in the attics?", embeddings: false))[0]);
        // Nothing the query holds is query syntax.
        Assert.Empty(Snippets(await scene.SearchAsync("zeppelin' | \\ :* & !( <-> 'x", embeddings: false)));
        // The message is read by the id the search gave, though it has no index entry.
        var hit = Hit(await scene.SearchAsync("attic", embeddings: false), "Heron");
        Assert.Equal("The server in the attic is called Heron.",
            (await scene.GetAsync(hit.GetProperty("id").GetString()!)).GetProperty("memory").GetProperty("content").GetString());
    }

    [PostgreSqlFact]
    public async Task ASearchThroughMessagesThatTakesTooLongSaysSoAndKeepsTheRest()
    {
        await using var scene = await Scene.CreateAsync();
        await new MemoryWikiStore(scene.Cs).UpsertAsync(scene.Owner, scene.Agent, "home/lamp", "Lamp", "The harbour lamp stays green.");
        await IndexPassagesAsync(scene.Services.Store);
        await using var connection = new NpgsqlConnection(scene.Cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var block = new NpgsqlCommand("LOCK TABLE messages IN ACCESS EXCLUSIVE MODE", connection, transaction)) await block.ExecuteNonQueryAsync();
        var result = await scene.SearchAsync("harbour lamp", embeddings: false);
        Assert.Single(Snippets(result));
        Assert.EndsWith("The search through earlier messages took too long; only saved memories were searched, so missing results are not proof of absence.",
            result.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task AMessageIsReadWithThoseAroundIt()
    {
        await using var scene = await Scene.CreateAsync();
        var conversation = await scene.ConversationAsync("Trip");
        var ids = new List<Guid>();
        foreach (var (role, text) in new[] { ("user", "Too early."), ("user", "Where do we sleep?"), ("assistant", "In the lodge."), ("user", "Is it booked?"),
            ("assistant", "Yes, until Sunday."), ("user", "Taken back."), ("user", new string('x', 700)), ("user", "Too late.") })
            ids.Add(await scene.MessageAsync(text, conversation, role, at: $"2026-05-04T12:{ids.Count:00}:00Z"));
        await scene.ExecuteAsync("UPDATE messages SET transcript_hidden_by=gen_random_uuid() WHERE id=@id", ("id", ids[5]));

        var result = await scene.GetAsync(MemoryTools.StableId(ids[3]));
        Assert.Equal(["found", "memory", "before", "after"], result.EnumerateObject().Select(property => property.Name));
        Assert.Equal(["id", "when", "from", "conversation", "content"], result.GetProperty("memory").EnumerateObject().Select(property => property.Name));
        string[] Side(string name) => [.. result.GetProperty(name).EnumerateArray().Select(item => $"{item.GetProperty("from").GetString()}: {item.GetProperty("snippet").GetString()}")];
        Assert.Equal(["user: Where do we sleep?", "agent: In the lodge."], Side("before"));
        // The one taken back by a rewind is not among them, and a long one is cut.
        Assert.Equal(["agent: Yes, until Sunday.", "user: " + new string('x', 499) + "…"], Side("after"));
    }

    [PostgreSqlFact]
    public async Task ACorrectionThatStillWaitsIsToldWithWhatItChanges()
    {
        await using var scene = await Scene.CreateAsync();
        var garage = await new MemoryWikiStore(scene.Cs).UpsertAsync(scene.Owner, scene.Agent, "home/garage", "Garage", "The garage door code is stored under Falcon.");
        await IndexPassagesAsync(scene.Services.Store);
        var queue = new MemoryEditQueue(scene.Cs);
        async Task<Guid> Ask(MemoryEditAction action, string text, string status = "pending", Guid? agent = null)
        {
            var id = (await queue.EnqueueAsync(scene.Owner, agent ?? scene.Agent, action, text)).Id;
            if (status is "curated" or "failed")
                await scene.ExecuteAsync("UPDATE memory_write_candidates SET status=@status, last_error=CASE WHEN @status='failed' THEN 'curation_failed' END WHERE id=@id",
                    ("id", id), ("status", status));
            return id;
        }
        await Ask(MemoryEditAction.Revise, "The garage door code is under Heron now, not Falcon.");
        await Ask(MemoryEditAction.Forget, "The name of the dentist.");
        await Ask(MemoryEditAction.Revise, "The garage door code: refused by the curator.", "curated");
        await Ask(MemoryEditAction.Revise, "The garage door code: failed.", "failed");
        await Ask(MemoryEditAction.Forget, "The garage door code of another agent.", agent: await scene.AgentAsync(scene.Owner));

        foreach (var embeddings in new[] { true, false })
        {
            var result = await scene.SearchAsync("garage door code", embeddings: embeddings);
            var change = Assert.Single(result.GetProperty("requested_changes").EnumerateArray());
            Assert.Equal("revise", change.GetProperty("action").GetString());
            Assert.Equal("The garage door code is under Heron now, not Falcon.", change.GetProperty("request").GetString());
            Assert.StartsWith(MemoryRecallTool.WaitingNote, result.GetProperty("note").GetString(), StringComparison.Ordinal);
        }
        // Not about the query: nothing is said. One that names a memory the search found is told, whatever its words.
        Assert.False((await scene.SearchAsync("bicycle")).TryGetProperty("requested_changes", out _));
        await Ask(MemoryEditAction.Forget, $"{MemoryTools.StableId(garage.Id)}: sold.");
        Assert.Equal("forget", (await scene.SearchAsync("garage door code")).GetProperty("requested_changes")[0].GetProperty("action").GetString());
        // memory_list has no query: the newest ones.
        Assert.Equal(2, (await scene.Tool().WaitingAsync(null, [], CancellationToken.None))!.Count);
    }

    /// <summary>
    /// Eight pages and eight messages about a pump, more than any list of four holds. The first page has two matching passages:
    /// a wider search also finds the second one, which the list of four does not show.
    /// </summary>
    private static async Task<Scene> PumpsAsync(bool reranker, ProviderOutageTracker? outages = null)
    {
        var scene = await Scene.CreateAsync(reranker, outages);
        var wiki = new MemoryWikiStore(scene.Cs);
        await wiki.UpsertAsync(scene.Owner, scene.Agent, "home/notes", "Notes",
            "## Watering\nThe garden pump: a pump for the garden.\n## Winter\nPump off.");
        foreach (var (title, text) in new[] { ("Heating", "The garden pump heats."), ("Pond", "The garden pond pump."), ("Cellar", "A garden pump downstairs."),
            ("Car", "The fuel pump was replaced."), ("Boat", "The bilge pump needs a check."), ("Pool", "The pool pump runs at night."), ("Well", "The well pump is deep.") })
            await wiki.UpsertAsync(scene.Owner, scene.Agent, "home/" + title.ToLowerInvariant(), title, text);
        await IndexPassagesAsync(scene.Services.Store);
        foreach (var (title, text) in new[] { ("One", "The garden pump hums."), ("Two", "Is the garden pump on?"), ("Three", "Buy a pump filter for the garden."), ("Four", "That pump was cheap."),
            ("Five", "A pump for the tent."), ("Six", "The bicycle pump is lost."), ("Seven", "Who took my pump?"), ("Eight", "The pump warranty ends in May.") })
            await scene.MessageAsync(text, await scene.ConversationAsync(title));
        return scene;
    }

    private const string PumpQuery = "garden pump";

    private static Task<string> RawAsync(Scene scene, int limit = 4, CancellationToken token = default) =>
        scene.Tool().SearchAsync(new(PumpQuery, limit), Guid.NewGuid(), null, token);

    private static IReadOnlyList<double> ScoresOf(IReadOnlyList<string> documents, params string[] best) =>
        [.. documents.Select(document => Array.FindIndex(best, word => document.Contains(word, StringComparison.Ordinal)) is >= 0 and var place ? 0.9 - place * 0.1 : 0.01)];

    private static string[] Shown(string raw)
    {
        using var result = JsonDocument.Parse(raw);
        return Snippets(result.RootElement);
    }

    [PostgreSqlFact]
    public async Task WithARerankerTheBestOfAllThatWasFoundTakeThePlaces()
    {
        await using var scene = await PumpsAsync(reranker: false);
        var today = Shown(await RawAsync(scene));
        Assert.Equal(4, today.Length);
        Assert.Equal(0, scene.Services.Reranker.Calls);
        await scene.ExecuteAsync("UPDATE provider_defaults SET default_reranking_provider_id=@id WHERE owner_user_id IS NULL", ("id", scene.Providers.Reranker));

        (string Query, IReadOnlyList<string> Documents) asked = ("", []);
        void Score(params string[] best) => scene.Services.Reranker.Reply = (query, documents, _) =>
        {
            asked = (query, documents);
            return Task.FromResult(ScoresOf(documents, best));
        };
        Score("deep", "warranty", "tent", "bilge");
        Assert.Equal(["Page: Well\nThe well pump is deep.", "The pump warranty ends in May.", "A pump for the tent.", "Page: Boat\nThe bilge pump needs a check."],
            Shown(await RawAsync(scene)));
        // One request with the query and every hit of both sides, each once and as the model is shown it.
        Assert.Equal(1, scene.Services.Reranker.Calls);
        Assert.Equal(PumpQuery, asked.Query);
        Assert.Equal(16, asked.Documents.Count);
        Assert.Equal(16, asked.Documents.Distinct(StringComparer.Ordinal).Count());
        Assert.All(today.Where(snippet => !snippet.StartsWith("Page: Notes", StringComparison.Ordinal)), snippet => Assert.Contains(snippet, asked.Documents));

        // A side with hits keeps its third of the places whatever the scores, and a single place goes to the best of all.
        Score("warranty", "tent", "bicycle", "Who took");
        var shown = Shown(await RawAsync(scene));
        Assert.Equal(["The pump warranty ends in May.", "A pump for the tent.", "The bicycle pump is lost."], shown[..3]);
        Assert.StartsWith("Page: ", shown[3], StringComparison.Ordinal);
        Assert.Equal(["The pump warranty ends in May."], Shown(await RawAsync(scene, 1)));
    }

    [PostgreSqlFact]
    public async Task WithoutUsableScoresTheListIsTheOneOfASearchWithoutAReranker()
    {
        await using var tracker = new ProviderOutageTracker(new ProviderOutageTests.ScriptedProbe(), new ProviderOutageTests.RecordingOutageStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderOutageTracker>.Instance);
        await using var scene = await PumpsAsync(reranker: false, tracker);
        var (four, six) = (await RawAsync(scene), await RawAsync(scene, MemoryTools.DefaultSearchLimit));
        // The wider search would show more of the first page: the list must not come from it.
        var saved = await new MemoryWikiStore(scene.Cs).Recall.SearchAsync(scene.Owner, scene.Agent, ["garden", "pump"],
            await scene.Services.Store.EmbedQueryAsync(scene.Owner, PumpQuery, CancellationToken.None),
            new(Transcripts: false, ExcludeConversation: null, ExplicitRemembers: true, WholePageFallback: true), MemoryRecallSearch.ListSize, CancellationToken.None);
        string Notes(int limit) => MemoryRecallSearch.ToolResults(saved.Candidates, limit, RecallWords.Parse(PumpQuery), new HashSet<string>(StringComparer.Ordinal))
            .Single(page => page.Snippet.StartsWith("Page: Notes", StringComparison.Ordinal)).Snippet;
        Assert.NotEqual(Notes(4), Notes(MemoryRecallSearch.ListSize));
        Assert.Contains(Notes(4), Shown(four));

        await scene.ExecuteAsync("UPDATE provider_defaults SET default_reranking_provider_id=@id WHERE owner_user_id IS NULL", ("id", scene.Providers.Reranker));
        var reranker = scene.Services.Reranker;
        async Task SameAsync(int calls)
        {
            reranker.Calls = 0;
            Assert.Equal(four, await RawAsync(scene));
            Assert.Equal(six, await RawAsync(scene, MemoryTools.DefaultSearchLimit));
            Assert.Equal(calls, reranker.Calls);
        }
        reranker.Failure = new HttpRequestException("down");
        await SameAsync(2);
        reranker.Failure = null;
        reranker.Reply = (_, documents, _) => Task.FromResult<IReadOnlyList<double>>([.. documents.Skip(1).Select(_ => 0.5)]);
        await SameAsync(2);
        reranker.Reply = (_, documents, _) => Task.FromResult<IReadOnlyList<double>>([.. documents.Select((_, index) => index == 0 ? double.NaN : 0.5)]);
        await SameAsync(2);
        reranker.Reply = async (_, documents, token) =>
        {
            await Task.Delay(TimeSpan.FromMinutes(5), token);
            return ScoresOf(documents, "warranty");
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await SameAsync(2);
        Assert.InRange(watch.Elapsed, 2 * MemoryRecallTool.RerankBudget, 2 * MemoryRecallTool.RerankBudget + TimeSpan.FromSeconds(10));

        // Known to be down, or switched off: it is not asked at all.
        reranker.Reply = (_, documents, _) => Task.FromResult(ScoresOf(documents, "warranty"));
        Assert.NotEqual(four, await RawAsync(scene));
        var provider = (await scene.Services.Registry.GetDefaultRerankingAsync(scene.Owner, CancellationToken.None))!;
        await scene.ExecuteAsync("UPDATE providers SET enabled=FALSE WHERE id=@id", ("id", provider.Id));
        await SameAsync(0);
        await scene.ExecuteAsync("UPDATE providers SET enabled=TRUE WHERE id=@id", ("id", provider.Id));
        await tracker.ReportAsync(provider, scene.Owner, new(ProviderTransientRetry.FailureKind.Connection, null, null), CancellationToken.None);
        await SameAsync(0);
    }

    [PostgreSqlFact]
    public async Task ForARerankerMoreMessagesAreReadThanTheListWithoutItsScoresComesFrom()
    {
        await using var scene = await Scene.CreateAsync(reranker: false);
        // Has both words of the query, but 50 others are a little nearer to it: a search for six results reads 48 messages.
        const string far = "Garden pump: seal leaked, called Ostler, ordered gasket, twice.";
        await scene.MessageAsync(far, await scene.ConversationAsync("Far"));
        for (var index = 0; index < 50; index++) await scene.MessageAsync($"Pump item{index}", await scene.ConversationAsync("Near"));
        var today = await RawAsync(scene, 6);
        Assert.DoesNotContain(far, Shown(today));

        await scene.ExecuteAsync("UPDATE provider_defaults SET default_reranking_provider_id=@id WHERE owner_user_id IS NULL", ("id", scene.Providers.Reranker));
        scene.Services.Reranker.Reply = (_, documents, _) => Task.FromResult(ScoresOf(documents, "gasket"));
        Assert.Equal(far, Shown(await RawAsync(scene, 6))[0]);
        scene.Services.Reranker.Failure = new HttpRequestException("down");
        Assert.Equal(today, await RawAsync(scene, 6));

        // The context holds the texts of all 48: without scores no message is left and the note says so, with them the far one is found.
        var context = new MessagesInContext(Guid.NewGuid(), [.. Enumerable.Range(0, 50).Select(index =>
            new HarnessDurableMessage(Guid.NewGuid(), null, null, "user", $"Pump item{index}", DateTime.UtcNow))], []);
        var result = await scene.SearchAsync(PumpQuery, inContext: context);
        Assert.Empty(Snippets(result));
        Assert.Equal(MemoryRecallTool.InContextNote, result.GetProperty("note").GetString());
        scene.Services.Reranker.Failure = null;
        result = await scene.SearchAsync(PumpQuery, inContext: context);
        Assert.Equal([far], Snippets(result));
        Assert.False(result.TryGetProperty("note", out _));
    }

    [PostgreSqlFact]
    public async Task TheRerankerIsOnlyAskedWhenItCanChangeTheListAndACancelledRunEndsItsRequest()
    {
        await using var scene = await PumpsAsync(reranker: true);
        var reranker = scene.Services.Reranker;
        // Without the query's vector everything goes by words, as it does without a reranker.
        Assert.NotEmpty(Snippets(await scene.SearchAsync(PumpQuery, 4, embeddings: false)));
        scene.Services.Embedding.Failure = null;
        // Another agent has three hits for its six places.
        var agent = await scene.AgentAsync(scene.Owner);
        foreach (var text in new[] { "The garden pump of the neighbour squeaks loudly every single morning.", "The garden pump!", "Pump the tyres." })
            await scene.MessageAsync(text, await scene.ConversationAsync("Other", agent));
        Assert.Equal(3, Snippets(await scene.SearchAsync(PumpQuery, agent: agent)).Length);
        Assert.Equal(0, reranker.Calls);

        // Just saved and not indexed: it is in the list although nothing says how near it is, so it stays, stands first and is not sent.
        const string saved = "The garden pump key hangs by the door.";
        await scene.MessageAsync("A garden pump.", await scene.ConversationAsync("Other", agent));
        await new MemoryWikiStore(scene.Cs).UpsertAsync(scene.Owner, agent, "shed", "Shed", "The garden pump and hose.");
        await IndexPassagesAsync(scene.Services.Store);
        await new MemoryEditQueue(scene.Cs).EnqueueAsync(scene.Owner, agent, MemoryEditAction.Remember, saved);
        reranker.Failure = new HttpRequestException("down");
        Assert.Contains(saved, Snippets(await scene.SearchAsync(PumpQuery, 4, agent: agent)));
        (reranker.Failure, reranker.Calls) = (null, 0);
        IReadOnlyList<string> asked = [];
        reranker.Reply = (_, documents, _) =>
        {
            asked = documents;
            return Task.FromResult(ScoresOf(documents, "tyres", "hose", "neighbour"));
        };
        Assert.Equal([saved, "Pump the tyres.", "Page: Shed\nThe garden pump and hose.", "The garden pump of the neighbour squeaks loudly every single morning."],
            Snippets(await scene.SearchAsync(PumpQuery, 4, agent: agent)));
        Assert.Equal((1, 5), (reranker.Calls, asked.Count));
        Assert.DoesNotContain(saved, asked);

        using var run = new CancellationTokenSource();
        var ended = false;
        reranker.Reply = async (_, documents, token) =>
        {
            await run.CancelAsync();
            try { await Task.Delay(TimeSpan.FromMinutes(5), token); }
            finally { ended = token.IsCancellationRequested; }
            return ScoresOf(documents);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RawAsync(scene, 4, run.Token));
        Assert.True(ended);
    }

    // PostgreSQL plans each read by its row count, so the two may join their rows in different ways.
    [PostgreSqlFact]
    public async Task OfAWiderReadTheNearestAreTheRowsOfASmallerOneInItsOrderAlsoWhereHitsAreEqual()
    {
        await using var scene = await Scene.CreateAsync();
        var conversation = await scene.ConversationAsync("Words");
        string[] words = ["pump", "garden", "fuse", "lamp", "door"];
        for (var index = 0; index < 200; index++)
            await scene.MessageAsync($"{words[index % 5]} {words[index / 5 % 5]}", conversation, at: index % 4 == 0 ? "2026-05-05T12:30:00Z" : "2026-05-04T12:30:00Z");
        var connection = new NpgsqlConnectionStringBuilder(scene.Cs) { Pooling = false };
        connection.Options = $"{connection.Options} -c enable_nestloop=off -c enable_hashjoin=off".Trim();
        var store = scene.Services.Store;
        foreach (var query in new[] { PumpQuery, "lamp" })
        {
            var embedding = await store.EmbedQueryAsync(scene.Owner, query, CancellationToken.None);
            async Task<List<MemoryStore.MemorySearchResult>> ReadAsync(MemoryStore from, int limit) =>
                await from.CandidatesAsync(scene.Owner, scene.Agent, query, limit, CancellationToken.None, embedding);
            foreach (var wide in new[] { await ReadAsync(store, MemoryRecallSearch.ListSize), await ReadAsync(Create(connection.ConnectionString).Store, MemoryRecallSearch.ListSize) })
            {
                Assert.Equal(160, wide.Count);
                foreach (var limit in new[] { 1, 6, MemoryTools.MaxLimit })
                    Assert.Equal((await ReadAsync(store, limit)).Select(hit => hit.Id), MemoryStore.Nearest(wide, limit).Select(hit => hit.Id));
            }
        }
    }
}
