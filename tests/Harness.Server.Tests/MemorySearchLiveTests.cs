using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// How often memory_search shows the text that answers, opt-in and with real models: the invented questions, pages and
/// messages of tests/fixtures/memory-search-recall.json on the test database, the real tool, once without and once with a
/// reranking default. Right hits by group and side go to report.md in HARNESS_TEST_MEMORY_SEARCH_OUTPUT; questions.json
/// holds both lists, and up to 20 hits of each side with the reranker's score for the text the tool shows, so that other
/// ways to choose can be compared without a new request. The servers, their models and key: <see cref="LiveRecallServer"/>,
/// whose answers stay in the same directory. About 90 embedding and 600 reranking requests the first time.
/// </summary>
public sealed class MemorySearchLiveTests(ITestOutputHelper output)
{
    private const int Limit = MemoryTools.DefaultSearchLimit;
    private const int Pool = 20;

    private sealed record Shown(string Key, bool Answers);

    private sealed record Question(string Group, string Side, string Text, string[] Right, string? Value, string[]? Old);

    [PostgreSqlFact]
    public async Task HowOftenTheAnswerIsAmongTheResultsWithAndWithoutTheReranker()
    {
        if (LiveRecallServer.Setting("EMBEDDING_URL") is not { } embeddingUrl || LiveRecallServer.Setting("RERANKER_URL") is not { } rerankerUrl
            || Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_SEARCH_OUTPUT") is not { Length: > 0 } directory)
        {
            Assert.Skip($"Set {LiveRecallServer.Variables} and HARNESS_TEST_MEMORY_SEARCH_OUTPUT to measure memory_search with real models.");
            return;
        }
        Directory.CreateDirectory(directory);
        var token = TestContext.Current.CancellationToken;
        using var server = new LiveRecallServer(embeddingUrl, rerankerUrl, Path.Combine(directory, "answers.jsonl"));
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
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tests/fixtures/memory-search-recall.json")), token));
        var keys = new Dictionary<Guid, string>();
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
            details.Add(await DetailsAsync(question, today[index], reranked[index]));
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
                using var result = JsonDocument.Parse(await tool.SearchAsync(new(question.Text, Limit), Guid.NewGuid(), null, token));
                lists.Add([.. result.RootElement.GetProperty("results").EnumerateArray().Select(hit =>
                    new Shown(keys[Guid.Parse(Text(hit, "id")["memory:".Length..])], Answers(question, Text(hit, "snippet"))))]);
            }
            return [.. lists];
        }

        // What each side found beyond the results, in its own order, with the score the tool orders both by.
        async Task<object> DetailsAsync(Question question, Shown[] without, Shown[] with)
        {
            var words = RecallWords.Parse(question.Text);
            var (searchWords, literal) = ActiveMemoryText.SearchWords(question.Text);
            var embedding = await store.EmbedQueryAsync(owner, question.Text, token);
            var saved = (await wiki.Recall.SearchAsync(owner, agent, searchWords, embedding, new(Transcripts: false, ExcludeConversation: null,
                ExplicitRemembers: true, WholePageFallback: true, literal, words), MemoryRecallSearch.ListSize, token)).Candidates;
            var texts = new HashSet<string>(StringComparer.Ordinal);
            var first = MemoryRecallSearch.ToolResults(saved, MemoryTools.MaxLimit, words, texts);
            var known = first.Select(page => page.Id).ToHashSet();
            ActiveMemoryCandidate[] others = [.. saved.Where(candidate => !known.Contains(candidate.SourceId))];
            var pages = first.Concat(others.Length == 0 ? [] : MemoryRecallSearch.ToolResults(others, Pool - MemoryTools.MaxLimit, words, texts))
                .Select(page => (Key: keys[page.Id], Score: page.Cosine + 0.08 * words.Share(page.Text) + 0.02, page.Cosine, Text: page.Snippet)).ToArray();
            var messages = (await store.SearchAsync(owner, agent, question.Text, Pool, token, embedding))
                .Select(message => (Key: keys[message.Id], Score: (double?)(message.SemanticScore + 0.08 * words.Share(message.Content) + 0.02 * message.RecencyScore),
                    Cosine: (double?)message.SemanticScore, Text: words.Cut(message.Content, MemoryTools.MaxSnippetLength).Text)).ToArray();
            return new
            {
                question.Group, question.Side, question.Text, question.Right, question.Old, today = without, reranked = with,
                pages = await ScoredAsync(pages), messages = await ScoredAsync(messages)
            };

            async Task<object> ScoredAsync((string Key, double? Score, double? Cosine, string Text)[] hits)
            {
                if (hits.Length == 0) return new { ms = 0.0, hits = Array.Empty<object>() };
                var scores = await new LlamaCppRerankTransport(server).RerankAsync(reranking, question.Text, [.. hits.Select(hit => hit.Text)], token);
                return new
                {
                    ms = server.RerankMilliseconds,
                    hits = hits.Select((hit, index) => new { hit.Key, hit.Score, hit.Cosine, rerank = scores[index], hit.Text.Length, answers = Answers(question, hit.Text) })
                };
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
