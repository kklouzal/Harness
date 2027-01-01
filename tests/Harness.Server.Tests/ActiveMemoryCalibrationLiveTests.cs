using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The calibration harness behind the built-in thresholds, opt-in:
/// it seeds a realistic Wiki (tests/fixtures/active-memory-calibration.json plus filler pages to a realistic size) on the test
/// database, embeds and reranks with the real servers, scores every labelled message, fits each gate to its precision target,
/// estimates precision by two-fold cross-validation, and measures the no-model latency active memory adds and the passage
/// and message vector rebuild. Results go to HARNESS_TEST_ACTIVE_MEMORY_OUTPUT. The servers, their models and key: LiveRecallServer.
/// HARNESS_TEST_ACTIVE_MEMORY_SCORES_ONLY=1, for a server that is somebody else's, leaves out the latency and rebuild parts with
/// their thousands of requests, and writes every candidate with its score at several depths to candidates.json instead.
/// </summary>
public sealed class ActiveMemoryCalibrationLiveTests(ITestOutputHelper output)
{
    private const int FillerPages = 270;
    private const int TranscriptMessages = 20_000;
    private const int RebuildMessages = 1_000;

    // What a deeper rerank would do; the service itself reranks ActiveMemoryService.RerankDepth.
    private static readonly int[] OtherDepths = [8, 20];

    [PostgreSqlFact]
    public async Task CalibrateTheGatesAndMeasureLatencyAgainstTheDeployedModels()
    {
        if (LiveRecallServer.Setting("EMBEDDING_URL") is not { } embeddingUrl || LiveRecallServer.Setting("RERANKER_URL") is not { } rerankerUrl
            || LiveRecallServer.Setting("OUTPUT") is not { } outputDirectory)
        {
            Assert.Skip($"Set {LiveRecallServer.Variables} and HARNESS_TEST_ACTIVE_MEMORY_OUTPUT to run the calibration harness against real servers.");
            return;
        }
        Directory.CreateDirectory(outputDirectory);
        var scoresOnly = LiveRecallServer.Setting("SCORES_ONLY") is not null;
        // Kept answers would falsify the latency part.
        using var factory = new LiveRecallServer(embeddingUrl, rerankerUrl, scoresOnly ? Path.Combine(outputDirectory, "answers.jsonl") : null);
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var owner = (await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"calibration-{Guid.NewGuid():N}", "Calibration"), token)).Id;
        var embeddingId = Guid.NewGuid();
        var rerankerId = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await Execute(cs, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, embedding_dimensions, configuration)
            VALUES (@embedding, NULL, 'EmbeddingGemma 2', 'llama.cpp', @embedding_url, @embedding_model, 120, TRUE, 90, 768, '{"useFor":["embeddings"]}'),
                   (@reranker, NULL, 'Qwen3 reranker', 'llama.cpp', @reranker_url, @reranker_model, 30, TRUE, 91, NULL, '{"useFor":["reranking"]}');
            INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT DO NOTHING;
            UPDATE provider_defaults SET default_embedding_provider_id=@embedding, default_reranking_provider_id=@reranker WHERE owner_user_id IS NULL;
            INSERT INTO agents (id, owner_user_id, name, system_prompt, active_memory, active_memory_summarize)
            VALUES (@agent, @owner, 'Assistant', 'Prompt', TRUE, FALSE);
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Calibration');
            """, ("embedding", embeddingId), ("reranker", rerankerId), ("embedding_url", embeddingUrl), ("reranker_url", rerankerUrl),
            ("embedding_model", factory.EmbeddingModel), ("reranker_model", factory.RerankerModel),
            ("agent", agent), ("owner", owner), ("conversation", conversation));
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var catalog = new ProviderAdapterCatalog([
            new LlamaCppProviderAdapter(context, new ProviderStatusProbe(factory), new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = cs }).Build();
        var registry = new ProviderRegistryStore(configuration);
        var store = new MemoryStore(cs, registry, catalog);
        var service = new ActiveMemoryService(configuration, registry, catalog, store, NullLogger<ActiveMemoryService>.Instance);
        var report = new StringBuilder();
        void Report(string line) { report.AppendLine(line); output.WriteLine(line); }

        // The Wiki: the labelled pages and filler pages on other subjects, at a realistic size.
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        using var dataset = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "tests/fixtures/active-memory-calibration.json"), token));
        var wiki = new MemoryWikiStore(cs);
        var pathOf = new Dictionary<Guid, string>();
        (string Path, string Title, string Markdown)[] pages = [.. dataset.RootElement.GetProperty("pages").EnumerateArray()
            .Select(page => (page.GetProperty("path").GetString()!, page.GetProperty("title").GetString()!, page.GetProperty("markdown").GetString()!)), .. Filler()];
        foreach (var (path, title, markdown) in pages)
            pathOf[(await wiki.UpsertAsync(owner, agent, path, title, markdown, token)).Id] = path;
        if (scoresOnly) await factory.WarmAsync((await registry.GetDefaultEmbeddingAsync(owner, token))!, pages.Select(page => (page.Title, page.Markdown)), token);
        var watch = Stopwatch.StartNew();
        var jobs = 0;
        while (await store.ProcessNextWikiPassageJobAsync(token)) jobs++;
        var passages = await Scalar<long>(cs, "SELECT count(*) FROM memory_wiki_passages WHERE embedding IS NOT NULL");
        Report($"Passage index build: {jobs} pages, {passages} passages embedded in {watch.Elapsed.TotalSeconds:F1} s.");

        // Every labelled message with and without the reranker.
        var messages = dataset.RootElement.GetProperty("messages").EnumerateArray()
            .Select(message => (Text: message.GetProperty("text").GetString()!,
                Relevant: message.GetProperty("relevant").EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal)))
            .ToArray();
        var reranker = await service.ResolveRerankerAsync(owner, token);
        Assert.NotNull(reranker);
        var withReranker = new List<ActiveMemoryCalibration.Sample>();
        var withoutReranker = new List<ActiveMemoryCalibration.Sample>();
        var retrieveTimes = new List<double>();
        var rerankTimes = new List<double>();
        var details = new List<object>();
        var rerankProvider = (await registry.GetDefaultRerankingAsync(owner, token))!;
        foreach (var (text, relevant) in messages)
        {
            var query = ActiveMemoryText.Query(text);
            watch.Restart();
            var plain = await service.RetrieveAsync(owner, agent, conversation, query, false, null, ActiveMemoryService.Deadline.Unbounded(TimeProvider.System), token);
            retrieveTimes.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            var reranked = await service.RetrieveAsync(owner, agent, conversation, query, false, reranker, ActiveMemoryService.Deadline.Unbounded(TimeProvider.System), token);
            rerankTimes.Add(watch.Elapsed.TotalMilliseconds);
            Assert.True(reranked.Reranked);
            Dictionary<string, bool> Labels(IEnumerable<ActiveMemoryCandidate> candidates) =>
                candidates.ToDictionary(candidate => candidate.Key, candidate => relevant.Contains(pathOf[candidate.SourceId]), StringComparer.Ordinal);
            withoutReranker.Add(new(plain.Candidates, plain.Background, false, Labels(plain.Candidates)));
            withReranker.Add(new(reranked.Candidates, reranked.Background, true, Labels(reranked.Candidates)));
            if (!scoresOnly) continue;
            var depths = new List<object>
            {
                new { depth = reranked.Candidates.Count, ms = factory.RerankMilliseconds, scores = reranked.Candidates.Select(candidate => candidate.Rerank) }
            };
            foreach (var depth in OtherDepths)
            {
                var scores = await new LlamaCppRerankTransport(factory).RerankAsync(rerankProvider, query,
                    [.. plain.Candidates.Take(depth).Select(ActiveMemoryService.RerankText)], token);
                depths.Add(new { depth, ms = factory.RerankMilliseconds, scores });
            }
            details.Add(new
            {
                text,
                relevant,
                background = plain.Background,
                // In the order of the fused list, which the scores follow.
                candidates = plain.Candidates.Select(candidate => new { path = pathOf[candidate.SourceId], candidate.Key, candidate.Cosine, candidate.LexicalMatch, candidate.Fused }),
                depths
            });
        }
        if (scoresOnly) await File.WriteAllTextAsync(Path.Combine(outputDirectory, "candidates.json"), JsonSerializer.Serialize(details, ActiveMemoryThresholds.Json), token);
        Report($"Messages: {messages.Length} ({messages.Count(message => message.Relevant.Count > 0)} with a relevant page).");
        Report($"Retrieval without reranker (embed + hybrid search), ms: {Percentiles(retrieveTimes)}");
        Report($"Retrieval with reranker (embed + hybrid search + rerank top {ActiveMemoryService.RerankDepth}), ms: {Percentiles(rerankTimes)}");

        var fitted = new Dictionary<string, ActiveMemoryThresholds>();
        foreach (var (name, samples) in new[] { ("qwen3-reranker", withReranker), (ActiveMemoryProfile.NoReranker, withoutReranker) })
        {
            var strict = ActiveMemoryCalibration.Fit(samples, false, ActiveMemoryCalibration.StrictTarget);
            var summarize = ActiveMemoryCalibration.Fit(samples, true, ActiveMemoryCalibration.SummarizeTarget);
            Assert.NotNull(strict);
            Assert.NotNull(summarize);
            fitted[name] = new(strict!.Value.Thresholds, summarize!.Value.Thresholds);
            Report($"Profile reranker={name}:");
            foreach (var (mode, fit, target, isSummarize) in new[] { ("strict", strict.Value, ActiveMemoryCalibration.StrictTarget, false),
                         ("summarize", summarize.Value, ActiveMemoryCalibration.SummarizeTarget, true) })
                Report($"  {mode}: {Describe(samples, fit.Thresholds, fit.Evaluation, isSummarize, target)}");
            // Stricter strict-gate targets than the design's ~90 %: what fewer false triggers would cost in recall.
            foreach (var target in new[] { 0.95, 0.98, 1.0 })
                Report(ActiveMemoryCalibration.Fit(samples, false, target) is { } tight
                    ? $"  strict at target {F(target)}: {Describe(samples, tight.Thresholds, tight.Evaluation, false, target)}"
                    : $"  strict at target {F(target)}: no feasible thresholds");
        }
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "thresholds.json"), JsonSerializer.Serialize(fitted, ActiveMemoryThresholds.Json), token);

        if (scoresOnly)
        {
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "report.md"), report.ToString(), token);
            return;
        }

        // The no-model latency active memory adds before the first provider call: the complete delivery (settings, embedding,
        // search, rerank, gate, recording) for each message on its own claimed run, with the fitted thresholds.
        await using (var ownerDb = await OwnerDb.BeginAsync(cs, owner, token))
        {
            foreach (var (name, thresholds) in fitted)
                await ActiveMemoryThresholdStore.AppendAsync(ownerDb.Connection, ownerDb.Transaction, owner, agent,
                    ActiveMemoryProfile.Key((await registry.GetDefaultEmbeddingAsync(owner, token))!,
                        name == ActiveMemoryProfile.NoReranker ? null : await registry.GetDefaultRerankingAsync(owner, token)),
                    "override", true, thresholds, null, token);
            await ownerDb.CommitAsync(token);
        }
        // One pass over every message; times are kept only when a list is given.
        async Task<int> DeliverAllAsync(List<double>? times)
        {
            var injected = 0;
            foreach (var (text, _) in messages)
            {
                var run = Guid.NewGuid();
                var message = Guid.NewGuid();
                await Execute(cs, """
                    INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (@message, @owner, @conversation, @run, 0, 'user', @text);
                    """, ("run", run), ("owner", owner), ("conversation", conversation), ("message", message), ("text", text));
                var claim = (await RunWorker.ClaimAsync(cs, token))!;
                var scope = await Scalar<Guid>(cs, "SELECT execution_scope_id FROM runs WHERE id=@run", ("run", run));
                watch.Restart();
                var note = await service.DeliverAsync(new(claim, scope, message, 0, text, []), token);
                times?.Add(watch.Elapsed.TotalMilliseconds);
                if (note is not null) injected++;
                await Execute(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
            }
            return injected;
        }
        foreach (var (label, past) in new[] { ("Wiki only", false), ("Wiki and past conversations", true) })
        {
            if (past) await SeedTranscriptsAsync(cs, owner, agent, registry, token);
            await Execute(cs, "UPDATE agents SET active_memory_past_conversations=@past WHERE id=@agent", ("past", past), ("agent", agent));
            // A discarded warm-up pass (reranker on, so both paths' tables and the reranker are warm): otherwise whichever
            // series runs first after seeding pays the cold caches (measured: 432 ms p95 first, 197 ms second, same series).
            await Execute(cs, "UPDATE provider_defaults SET default_reranking_provider_id=@reranker WHERE owner_user_id IS NULL", ("reranker", rerankerId));
            await DeliverAllAsync(null);
            foreach (var withRerank in new[] { true, false })
            {
                await Execute(cs, "UPDATE provider_defaults SET default_reranking_provider_id=@reranker WHERE owner_user_id IS NULL",
                    ("reranker", withRerank ? rerankerId : (object)DBNull.Value));
                var times = new List<double>();
                var injected = await DeliverAllAsync(times);
                Report($"Added latency, {label}, {(withRerank ? "with" : "without")} reranker, summarize off, {messages.Length} messages: {Percentiles(times)}; injected {injected}.");
                // The design's target (section 11): the no-model path adds under 200 ms at p95. The default (Wiki only)
                // without a reranker must meet it; the other cases are measured and reported.
                if (!past && !withRerank) Assert.True(P95(times) < 200, $"Added p95 {P95(times):F1} ms is not under 200 ms.");
            }
        }

        // Rebuild after the task-format change: every message vector of a realistic transcript is re-embedded by the index worker.
        await Execute(cs, "UPDATE provider_defaults SET default_reranking_provider_id=@reranker WHERE owner_user_id IS NULL", ("reranker", rerankerId));
        await Execute(cs, """
            DELETE FROM agent_memories WHERE conversation_id IN (SELECT id FROM conversations WHERE title LIKE 'Rebuild %');
            """);
        var rebuildConversation = Guid.NewGuid();
        await Execute(cs, """
            INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (@conversation, @owner, @agent, 'Rebuild set');
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
            SELECT gen_random_uuid(), @owner, @conversation, CASE WHEN n % 2 = 0 THEN 'user' ELSE 'assistant' END,
                'Rebuild message ' || n || ': ' || repeat('we discussed the deployment plan, the database migration and the backup schedule. ', 1 + n % 6)
            FROM generate_series(1, @count) n;
            """, ("conversation", rebuildConversation), ("owner", owner), ("agent", agent), ("count", RebuildMessages));
        watch.Restart();
        var indexed = 0;
        while (await store.ProcessNextIndexJobAsync(token)) indexed++;
        Report($"Message vector rebuild: {indexed} index jobs ({RebuildMessages} messages of 90-540 characters) in {watch.Elapsed.TotalSeconds:F1} s "
            + $"({indexed / Math.Max(0.001, watch.Elapsed.TotalSeconds):F1} messages/s, one at a time as the index worker runs them).");
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "report.md"), report.ToString(), token);
    }

    private static string Describe(IReadOnlyList<ActiveMemoryCalibration.Sample> samples, ActiveMemoryGateThresholds thresholds,
        ActiveMemoryCalibration.Evaluation evaluation, bool summarize, double target)
    {
        var positives = samples.Count(sample => sample.Labels.Values.Any(value => value));
        var hits = samples.Count(sample =>
        {
            var gate = ActiveMemoryGate.Evaluate(sample.Candidates, sample.Background, sample.Reranked, thresholds, summarize);
            return gate.Passed && gate.Selected.Any(candidate => sample.Labels.GetValueOrDefault(candidate.Key));
        });
        var negativesFired = samples.Count(sample => !sample.Labels.Values.Any(value => value)
            && ActiveMemoryGate.Evaluate(sample.Candidates, sample.Background, sample.Reranked, thresholds, summarize).Passed);
        var cross = CrossValidate(samples, summarize, target);
        return $"thresholds minScore={F(thresholds.MinScore)} minMargin={F(thresholds.MinMargin)} semanticBypass={F(thresholds.SemanticBypass)}; "
            + $"in-sample precision {F(evaluation.Precision)} ({evaluation.Relevant}/{evaluation.Passages} passages), fired on {evaluation.Fired}/{samples.Count} messages, "
            + $"recall of messages with a relevant page {hits}/{positives}, fired on {negativesFired} of {samples.Count - positives} unrelated messages; "
            + $"two-fold held-out precision {F(cross.Precision)} ({cross.Relevant}/{cross.Passages}), held-out fired {cross.Fired}/{samples.Count}.";
    }

    private static (double Precision, int Relevant, int Passages, int Fired) CrossValidate(IReadOnlyList<ActiveMemoryCalibration.Sample> samples,
        bool summarize, double target)
    {
        int relevant = 0, passages = 0, fired = 0;
        for (var fold = 0; fold < 2; fold++)
        {
            var train = samples.Where((_, index) => index % 2 != fold).ToArray();
            var test = samples.Where((_, index) => index % 2 == fold).ToArray();
            if (ActiveMemoryCalibration.Fit(train, summarize, target) is not { } fit) continue;
            var evaluation = ActiveMemoryCalibration.Evaluate(test, fit.Thresholds, summarize);
            (relevant, passages, fired) = (relevant + evaluation.Relevant, passages + evaluation.Passages, fired + evaluation.Fired);
        }
        return (passages == 0 ? 0 : relevant / (double)passages, relevant, passages, fired);
    }

    // Filler pages on subjects no labelled message asks about (archived project logs), so the index is production-sized.
    private static IEnumerable<(string Path, string Title, string Markdown)> Filler()
    {
        string[] words = ["aurora", "basalt", "cobalt", "delta", "ember", "fjord", "garnet", "harbor", "indigo", "juniper", "kestrel", "lumen",
            "meridian", "nimbus", "obsidian", "prairie", "quartz", "riverbend", "sierra", "tundra"];
        var random = new Random(20261109);
        for (var index = 0; index < FillerPages; index++)
        {
            var codename = words[index % words.Length] + "-" + words[(index / words.Length + 3) % words.Length];
            var builder = new StringBuilder($"# Archive: project {codename}\n");
            for (var section = 1; section <= 3; section++)
            {
                builder.Append($"## Status log {section}\n");
                for (var line = 0; line < 3; line++)
                    builder.Append($"Archived record {random.Next(1000, 9999)} for {codename}: milestone {random.Next(1, 40)} closed, "
                        + $"ticket queue {random.Next(10, 99)} reviewed, artefact bundle {random.Next(100, 999)} retained in cold storage.\n");
            }
            yield return ($"archive/{codename}-{index}", $"Archive {codename} {index}", builder.ToString());
        }
    }

    // A production-sized transcript in other conversations, with vectors of the right width (their values do not matter for
    // latency; every vector is compared exactly), and searchable text.
    private static async Task SeedTranscriptsAsync(string cs, Guid owner, Guid agent, ProviderRegistryStore registry, CancellationToken token)
    {
        var provider = (await registry.GetDefaultEmbeddingAsync(owner, token))!;
        await Execute(cs, """
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            SELECT ('00000000-0000-4000-8000-' || lpad(to_hex(n), 12, '0'))::uuid, @owner, @agent, 'History ' || n FROM generate_series(1, 200) n;
            CREATE TEMP TABLE seeded AS
            SELECT gen_random_uuid() AS id, ('00000000-0000-4000-8000-' || lpad(to_hex(1 + n % 200), 12, '0'))::uuid AS conversation,
                CASE WHEN n % 2 = 0 THEN 'user' ELSE 'assistant' END AS role,
                'History ' || n || ': we talked about ' || (ARRAY['the garden','the deployment','groceries','a movie','the weekend','work travel',
                    'the budget','music practice','a podcast','the weather'])[1 + n % 10] || ' and agreed on next steps for item ' || n AS content,
                clock_timestamp() - make_interval(hours => n) AS created
            FROM generate_series(1, @count) n;
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
            SELECT id, @owner, conversation, role, content, created FROM seeded;
            DELETE FROM memory_index_jobs WHERE source_message_id IN (SELECT id FROM seeded);
            INSERT INTO agent_memories (memory_id, owner_user_id, agent_id, conversation_id, source_message_id, role, content, content_hash,
                embedding, embedding_provider, embedding_model, embedding_dimensions, index_version, created_at, embedding_provider_fingerprint)
            SELECT gen_random_uuid(), @owner, @agent, conversation, id, role, content, sha256(convert_to(content, 'UTF8')),
                (SELECT array_agg(random()::real - 0.5) FROM generate_series(1, 768) WHERE id IS NOT NULL)::public.vector,
                @provider, @model, 768, @version, created, @fingerprint
            FROM seeded;
            """, ("owner", owner), ("agent", agent), ("count", TranscriptMessages), ("provider", provider.Id.ToString("D")),
            ("model", provider.Model), ("version", AttachmentIndexProjection.Version), ("fingerprint", EmbeddingIndexProfile.Fingerprint(provider)));
        await Execute(cs, "ANALYZE agent_memories; ANALYZE memory_wiki_passages; ANALYZE messages;");
    }

    private static string Percentiles(List<double> values)
    {
        var sorted = values.Order().ToArray();
        double At(double quantile) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(quantile * sorted.Length) - 1)];
        return $"min {F(sorted[0])}, p50 {F(At(0.5))}, p95 {F(At(0.95))}, max {F(sorted[^1])} (n={sorted.Length})";
    }

    private static double P95(List<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(0.95 * sorted.Length) - 1)];
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task Execute(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(string cs, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
