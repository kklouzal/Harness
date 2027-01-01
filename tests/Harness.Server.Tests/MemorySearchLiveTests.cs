using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// How often memory_search shows the text that answers, opt-in and with real models: the invented questions, pages and
/// messages of two sets in tests/fixtures on the test database, the real tool, once without and once with a reranking
/// default. In HARNESS_TEST_MEMORY_SEARCH_OUTPUT each set has a directory: report.md holds the right hits by group and side,
/// questions.json both lists, every page found and every message read, with the reranker's score for the text the tool
/// shows, so that other ways to choose can be compared without a new request. The servers, their models and key:
/// <see cref="LiveRecallServer"/>, whose answers stay beside the two. About 200 embedding and 3,000 reranking requests the
/// first time.
/// </summary>
public sealed class MemorySearchLiveTests(ITestOutputHelper output)
{
    private const int Limit = MemoryTools.DefaultSearchLimit;
    // So many results make the search read 160 messages.
    private const int Widest = 20;

    private sealed record Shown(string Key, bool Answers);

    private sealed record Question(string Group, string Side, string Text, string[] Right, string? Value, string[]? Old);

    [PostgreSqlTheory]
    [InlineData("memory-search-recall")]
    [InlineData("memory-search-recall-2")]
    public async Task HowOftenTheAnswerIsAmongTheResultsWithAndWithoutTheReranker(string set)
    {
        if (LiveRecallServer.Setting("EMBEDDING_URL") is not { } embeddingUrl || LiveRecallServer.Setting("RERANKER_URL") is not { } rerankerUrl
            || Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_SEARCH_OUTPUT") is not { Length: > 0 } directory)
        {
            Assert.Skip($"Set {LiveRecallServer.Variables} and HARNESS_TEST_MEMORY_SEARCH_OUTPUT to measure memory_search with real models.");
            return;
        }
        var token = TestContext.Current.CancellationToken;
        using var server = new LiveRecallServer(embeddingUrl, rerankerUrl, Path.Combine(Directory.CreateDirectory(directory).FullName, "answers.jsonl"));
        directory = Directory.CreateDirectory(Path.Combine(directory, set)).FullName;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"recall-{Guid.NewGuid():N}", "Recall"), token)).Id;
        var (agent, current, reranker) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions, configuration)
            VALUES (@embedding, NULL, 'Embedding', 'llama.cpp', @embedding_url, @embedding_model, 120, TRUE, 90, 768, '{"useFor":["embeddings"]}'),
                   (@reranker, NULL, 'Reranker', 'llama.cpp', @reranker_url, @reranker_model, 30, TRUE, 91, NULL, '{"useFor":["reranking"]}');
            INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT DO NOTHING;
            UPDATE provider_defaults SET default_embedding_provider_id=@embedding WHERE owner_user_id IS NULL;
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Assistant', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@current, @owner, @agent, 'Now');
            """, ("embedding", Guid.NewGuid()), ("reranker", reranker), ("embedding_url", embeddingUrl), ("reranker_url", rerankerUrl),
            ("embedding_model", server.EmbeddingModel), ("reranker_model", server.RerankerModel), ("agent", agent), ("owner", owner), ("current", current));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = cs }).Build();
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var catalog = new ProviderAdapterCatalog([new LlamaCppProviderAdapter(new OpenAiCompatibleContextService(server, discovery),
            new ProviderStatusProbe(server), new OpenAiChatTransport(server, discovery), new OpenAiEmbeddingTransport(server), new LlamaCppRerankTransport(server))]);
        var registry = new ProviderRegistryStore(configuration);
        var store = new MemoryStore(cs, registry, catalog);
        var wiki = new MemoryWikiStore(cs);
        var provider = (await registry.GetDefaultEmbeddingAsync(owner, token))!;

        using var dataset = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, $"../../../../../tests/fixtures/{set}.json")), token));
        var keys = new Dictionary<Guid, string>();
        // Of the searches in their order, first those without, then those with the reranker.
        var (times, characters) = (new List<double>(), new List<int>());
        await SeedAsync();

        var questions = dataset.RootElement.GetProperty("questions").EnumerateArray()
            .Select(question => question.Deserialize<Question>(JsonSerializerOptions.Web)!).ToArray();
        await server.WarmAsync(provider, questions.Select(question => EmbeddingTaskFormats.Query(provider, question.Text)), token);
        var tool = new MemoryRecallTool(owner, agent, current, wiki, new MemoryEditQueue(cs), store, null);
        var today = await SearchAllAsync();
        await ExecuteAsync(cs, "UPDATE provider_defaults SET default_reranking_provider_id=@reranker WHERE owner_user_id IS NULL", ("reranker", reranker));
        var reranking = (await registry.GetDefaultRerankingAsync(owner, token))!;
        var reranked = await SearchAllAsync();
        var asked = server.Reranks > 0;
        var details = new List<object>();
        foreach (var (question, index) in questions.Select((question, index) => (question, index)))
            details.Add(await DetailsAsync(question, index, today[index], reranked[index]));
        await File.WriteAllTextAsync(Path.Combine(directory, "questions.json"), JsonSerializer.Serialize(details, JsonSerializerOptions.Web), token);
        var report = (asked ? "" : "memory_search did not ask the reranker: both columns are the same list.\n\n") + Report(questions, today, reranked);
        output.WriteLine(report);
        await File.WriteAllTextAsync(Path.Combine(directory, "report.md"), report, token);

        async Task SeedAsync()
        {
            var pages = dataset.RootElement.GetProperty("pages").EnumerateArray().ToLookup(page => page.TryGetProperty("fresh", out _));
            await server.WarmAsync(provider, pages[false].Select(page => (Text(page, "title"), Text(page, "markdown"))), token);
            foreach (var page in pages[false]) await SaveAsync(page);
            while (await store.ProcessNextWikiPassageJobAsync(token)) { }
            Assert.Equal(0, await CountAsync("SELECT count(*) FROM memory_wiki_passages WHERE embedding IS NULL"));
            // Saved after the indexer last ran: found by words until it runs again.
            foreach (var page in pages[true]) await SaveAsync(page);

            var conversations = dataset.RootElement.GetProperty("conversations").EnumerateArray().Select(item => (Id: Guid.NewGuid(), Title: Text(item, "title"))).ToArray();
            foreach (var (id, title) in conversations)
                await ExecuteAsync(cs, "INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@id, @owner, @agent, @title)",
                    ("id", id), ("owner", owner), ("agent", agent), ("title", title));
            var messages = dataset.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            string Document(JsonElement message) => EmbeddingTaskFormats.Document(provider, null, Text(message, "text"));
            await server.WarmAsync(provider, messages.Select(Document), token);
            var embedding = new OpenAiEmbeddingTransport(server);
            foreach (var (message, place) in messages.Select((message, place) => (message, place)))
            {
                var (id, memory) = (Guid.NewGuid(), Guid.NewGuid());
                keys[memory] = Text(message, "key");
                // As the index worker stores it.
                await ExecuteAsync(cs, """
                    INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                    VALUES (@id, @owner, @conversation, @role, @text, clock_timestamp() - make_interval(days => @day) + make_interval(secs => @place));
                    DELETE FROM memory_index_jobs WHERE source_message_id=@id;
                    INSERT INTO agent_memories (memory_id, owner_user_id, agent_id, conversation_id, source_message_id, role, content, content_hash,
                        embedding, embedding_provider, embedding_model, embedding_dimensions, index_version, created_at, embedding_provider_fingerprint)
                    SELECT @memory, @owner, @agent, conversation_id, id, role, content, sha256(convert_to(content, 'UTF8')),
                        @embedding::public.vector, @provider, @model, 768, @version, created_at, @fingerprint FROM messages WHERE id=@id;
                    """, ("id", id), ("memory", memory), ("owner", owner), ("agent", agent),
                    ("conversation", conversations[message.GetProperty("conversation").GetInt32()].Id), ("role", Text(message, "role")), ("text", Text(message, "text")),
                    ("day", message.GetProperty("day").GetInt32()), ("place", place),
                    ("embedding", MemoryStore.ToVectorLiteral(await embedding.EmbedAsync(provider, Document(message), 768, token))),
                    ("provider", provider.Id.ToString("D")), ("model", provider.Model), ("version", AttachmentIndexProjection.Version),
                    ("fingerprint", EmbeddingIndexProfile.Fingerprint(provider)));
            }
            await ExecuteAsync(cs, "ANALYZE agent_memories; ANALYZE memory_wiki_passages; ANALYZE messages;");
        }

        async Task SaveAsync(JsonElement page) =>
            keys[(await wiki.UpsertAsync(owner, agent, Text(page, "path"), Text(page, "title"), Text(page, "markdown"), token)).Id] = "p:" + Text(page, "path");

        async Task<long> CountAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            return (long)(await command.ExecuteScalarAsync(token))!;
        }

        async Task<Shown[][]> SearchAllAsync()
        {
            var lists = new List<Shown[]>();
            foreach (var question in questions)
            {
                var before = server.Reranks;
                var text = await tool.SearchAsync(new(question.Text, Limit), Guid.NewGuid(), null, token);
                using var result = JsonDocument.Parse(text);
                characters.Add(text.Length);
                times.Add(server.Reranks == before ? 0 : server.RerankMilliseconds);
                lists.Add([.. result.RootElement.GetProperty("results").EnumerateArray().Select(hit =>
                    new Shown(keys[Guid.Parse(Text(hit, "id")["memory:".Length..])], Answers(question, Text(hit, "snippet"))))]);
            }
            return [.. lists];
        }

        // Everything each side found, with the score the tool orders both by.
        async Task<object> DetailsAsync(Question question, int index, Shown[] without, Shown[] with)
        {
            var words = RecallWords.Parse(question.Text);
            var (searchWords, literal) = ActiveMemoryText.SearchWords(question.Text);
            var embedding = await store.EmbedQueryAsync(owner, question.Text, token);
            var saved = (await wiki.Recall.SearchAsync(owner, agent, searchWords, embedding, new(Transcripts: false, ExcludeConversation: null,
                ExplicitRemembers: true, WholePageFallback: true, literal, words), MemoryRecallSearch.ListSize, token)).Candidates;
            var pages = MemoryRecallSearch.ToolResults(saved, MemoryRecallSearch.ListSize, words, new HashSet<string>(StringComparer.Ordinal));
            var read = await store.CandidatesAsync(owner, agent, question.Text, Widest, token, embedding);
            var nearest = read.OrderByDescending(message => message.SemanticScore).ThenByDescending(message => message.CreatedAt).ThenBy(message => message.Id).ToList();
            var (pageScores, messageScores) = (await ScoresAsync([.. pages.Select(page => page.Snippet)]),
                await ScoresAsync([.. read.Select(message => words.Cut(message.Content, MemoryTools.MaxSnippetLength).Text)]));
            return new
            {
                question.Group, question.Side, question.Text, question.Right, question.Old, today = without, reranked = with,
                milliseconds = times[questions.Length + index],
                characters = new[] { characters[index], characters[questions.Length + index] },
                pages = pages.Select((page, place) => new
                {
                    Key = keys[page.Id], Score = page.Cosine + 0.08 * words.Share(page.Text) + 0.02, rerank = pageScores[place], answers = Answers(question, page.Snippet)
                }),
                // In the order of the search; nearest: the place by meaning alone, which decides what a smaller search reads.
                messages = read.Select((message, place) => new
                {
                    Key = keys[message.Id], Score = message.SemanticScore + 0.08 * words.Share(message.Content) + 0.02 * message.RecencyScore, rerank = messageScores[place],
                    answers = Answers(question, words.Cut(message.Content, MemoryTools.MaxSnippetLength).Text), nearest = nearest.IndexOf(message) + 1, message.ConversationId
                })
            };

            async Task<List<double>> ScoresAsync(string[] texts)
            {
                var scores = new List<double>();
                foreach (var some in texts.Chunk(LiveRecallServer.MaximumTexts))
                    scores.AddRange(await new LlamaCppRerankTransport(server).RerankAsync(reranking, question.Text, some, token));
                return scores;
            }
        }
    }

    private static bool Answers(Question question, string text) => question.Value is { } value && text.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement item, string name) => item.GetProperty(name).GetString()!;

    private static string Report(Question[] questions, Shown[][] today, Shown[][] reranked)
    {
        var report = new StringBuilder($"Right hit among {Limit}, and its mean place, without and with the reranker.\n\n"
            + "| Questions | Number | Without | Place | With | Place |\n|---|---|---|---|---|---|\n");
        int[] answered = [.. Enumerable.Range(0, questions.Length).Where(index => questions[index].Right.Length > 0)];
        foreach (var (name, rows) in answered.GroupBy(index => questions[index].Group).Concat(answered.GroupBy(index => "answer in a " + questions[index].Side))
            .Select(group => (group.Key, group.ToArray())).Append(("all", answered)))
            report.AppendLine($"| {name} | {rows.Length} | {Found(today, rows)} | {Found(reranked, rows)} |");
        return report.ToString();

        string Found(Shown[][] lists, int[] rows)
        {
            int[] places = [.. rows.Select(index => Array.FindIndex(lists[index], hit => questions[index].Right.Contains(hit.Key)) + 1).Where(place => place > 0)];
            return string.Create(CultureInfo.InvariantCulture, $"{places.Length} | {(places.Length == 0 ? 0 : places.Average()):F2}");
        }
    }

    private static async Task ExecuteAsync(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }
}
