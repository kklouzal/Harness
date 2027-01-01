using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Start-of-run tool-pair maintenance below the trigger asks TensorFold for one exact
// count of the current context, not one per message and two per tool pair (2026-11-11:
// about 250 /v1/tokenize requests before every turn of a 44k-token voice conversation).
public sealed class ToolPairMaintenanceTokenizeTests(ITestOutputHelper output)
{
    private const int Runs = 70;
    private const string FirstMarker = "FIRST_VOICE_TURN_MARKER";
    private const string LatestMarker = "LATEST_VOICE_TURN_MARKER";

    [PostgreSqlFact]
    public async Task BelowTriggerMaintenanceCountsTheVoiceContextOnce()
    {
        var factory = CountingTensorFold();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = new ProviderConfig(Guid.NewGuid(), null, "TensorFold", ProviderTypes.TensorFold,
            new Uri("http://tensorfold.invalid/v1/"), "selected-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);

        var summaries = await WithVoiceConversationAsync(adapter, provider, (maintain, _) => maintain());

        var exact = Assert.Single(factory.Requests, request => request.Path == "/v1/tokenize");
        Assert.Equal(0L, summaries);
        // The one count is the whole current context (44,908 tokens on the served gemma4
        // tokenizer): the first and the latest turn, and every tool pair.
        using var body = JsonDocument.Parse(exact.Body!);
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(messages, message => message.GetProperty("content").ToString().Contains(FirstMarker, StringComparison.Ordinal));
        Assert.Contains(messages, message => message.GetProperty("content").ToString().Contains(LatestMarker, StringComparison.Ordinal));
        Assert.Equal(Runs, messages.Count(message => message.GetProperty("role").GetString() == "tool"));
    }

    // The tool-pair gate and conversation compaction decide one trigger
    // (docs/configuration.md, Compaction:TriggerPercentage), so they must count the
    // same request: the same transcript, tools and reasoning mode, byte for byte.
    [PostgreSqlFact]
    public async Task GateCountsTheRequestConversationCompactionCounts()
    {
        var factory = CountingTensorFold();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = new ProviderConfig(Guid.NewGuid(), null, "TensorFold", ProviderTypes.TensorFold,
            new Uri("http://tensorfold.invalid/v1/"), "selected-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);
        string[] bodies = [];

        await WithVoiceConversationAsync(adapter, provider, async (toolPair, compaction) =>
        {
            await toolPair();
            await compaction();
            bodies = factory.Requests.Where(request => request.Path == "/v1/tokenize").Select(request => request.Body!).ToArray();
        });

        Assert.Equal(2, bodies.Length);
        Assert.Equal(bodies[0], bodies[1]);
    }

    private static TensorFoldTestHttpClientFactory CountingTensorFold() =>
        new(async (request, cancellationToken) =>
            request.RequestUri!.AbsolutePath switch
            {
                "/v1/models" => TensorFoldTestHttpClientFactory.Json("{\"data\":[{\"id\":\"selected-model\"}]}"),
                "/health" => TensorFoldTestHttpClientFactory.Json(
                    "{\"ok\":true,\"backend\":\"tensorfold\",\"context_length\":262144}"),
                // About four bytes a token, as the served model tokenizes English prose.
                "/v1/tokenize" => TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
                {
                    count = (await request.Content!.ReadAsByteArrayAsync(cancellationToken)).Length / 4,
                    model = "selected-model",
                    context_length = 262144,
                    harness_tokenizer_version = 1
                })),
                var path => throw new InvalidOperationException($"Maintenance below the trigger must not request {path}.")
            });

    /// <summary>
    /// Opt-in measurement against a real TensorFold (HARNESS_TEST_TOKENIZE_URL, the server root, and
    /// HARNESS_TEST_TOKENIZE_MODEL): the tokenizer requests and elapsed time of start-of-run tool-pair
    /// maintenance on the same voice-shaped conversation, three passes in order. It only counts tokens.
    /// </summary>
    [PostgreSqlFact]
    public async Task LiveTensorFoldMaintenanceCost()
    {
        var url = Environment.GetEnvironmentVariable("HARNESS_TEST_TOKENIZE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TOKENIZE_MODEL");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_TOKENIZE_URL and HARNESS_TEST_TOKENIZE_MODEL to measure against a real TensorFold.");
        using var handler = new CountingHandler { InnerHandler = new SocketsHttpHandler() };
        var factory = new SharedHandlerFactory(handler);
        var discovery = new ThinkingControlDiscovery(factory);
        var adapter = new TensorFoldProviderAdapter(new(new(factory, discovery), discovery), new(factory), new(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(Guid.NewGuid(), null, "TensorFold", ProviderTypes.TensorFold,
            new Uri(url.TrimEnd('/') + "/v1/"), model, TimeSpan.FromSeconds(120), true, 0);
        var summaries = await WithVoiceConversationAsync(adapter, provider, async (maintain, _) =>
        {
            for (var pass = 1; pass <= 3; pass++)
            {
                handler.Reset();
                var clock = Stopwatch.StartNew();
                await maintain();
                output.WriteLine($"pass {pass}: {handler.Tokenize} tokenize requests "
                    + $"({handler.TokenizeMilliseconds:F0} ms in them, largest count {handler.LargestCount}), "
                    + $"{handler.Other} other requests, {clock.Elapsed.TotalMilliseconds:F0} ms elapsed");
            }
        });
        Assert.Equal(0L, summaries);
    }

    // A voice channel's history: short spoken turns, each with one tool pair and a spoken
    // reply, under a long agent prompt; about 44k tokens in all, far below the 70% trigger.
    private static async Task<long> WithVoiceConversationAsync(TensorFoldProviderAdapter adapter, ProviderConfig provider,
        Func<Func<Task>, Func<Task>, Task> maintain)
    {
        var connectionString = InstanceScope.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"tokenize-{Guid.NewGuid():N}", "Tokenize owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            var adapters = new ProviderAdapterCatalog([adapter]);
            var policy = new CompactionPolicySettings();
            var maintenance = new ToolPairCompactionMaintenance(configuration, policy, adapters,
                new ProviderCompactionService(policy, new ProviderRegistryStore(configuration), adapters),
                NullLogger<ToolPairCompactionMaintenance>.Instance);
            var conversation = Guid.NewGuid();
            var activeRun = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents (id, owner_user_id, name, system_prompt)
                VALUES (@agent, @owner, 'Voice', @prompt);
                INSERT INTO conversations (id, owner_user_id, agent_id, title)
                VALUES (@conversation, @owner, @agent, 'Voice room');
                INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at)
                SELECT gen_random_uuid(), @owner, @conversation, 'succeeded', start, start, start + interval '20 seconds'
                FROM (SELECT n, now() - interval '3 hours' + n * interval '1 minute' AS start
                      FROM generate_series(1, @runs) n) turn;
                WITH turn AS (
                    SELECT id, row_number() OVER (ORDER BY started_at) AS n, started_at
                    FROM runs WHERE conversation_id=@conversation)
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                SELECT gen_random_uuid(), @owner, @conversation, id, 0, 'user',
                       CASE WHEN n=1 THEN @first ELSE '' END || '[user: Kevin]: ' || left(@prose, 260), started_at
                FROM turn
                UNION ALL
                SELECT gen_random_uuid(), @owner, @conversation, id, 3, 'assistant', left(@prose, 420),
                       started_at + interval '15 seconds'
                FROM turn;
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json,
                    provider_result_content, command, status, stdout, stderr, exit_code,
                    requested_at, started_at, completed_at)
                SELECT gen_random_uuid(), @owner, @agent, @conversation, id, 1, 1,
                       'call-' || id::text, gen_random_uuid(), 'exec', '{"command":"date"}',
                       json_build_object('outcome', 'success', 'stdout', left(@prose, 1500))::text,
                       'date', 'succeeded', '', '', 0,
                       started_at + interval '5 seconds', started_at + interval '5 seconds', started_at + interval '6 seconds'
                FROM runs WHERE conversation_id=@conversation;
                INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
                VALUES (@active_run, @owner, @conversation, 'running', now());
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (gen_random_uuid(), @owner, @conversation, @active_run, 0, 'user', @latest);
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("active_run", activeRun);
                seed.Parameters.AddWithValue("runs", Runs);
                seed.Parameters.AddWithValue("prompt", Prose(40_000));
                seed.Parameters.AddWithValue("prose", Prose(2_000));
                seed.Parameters.AddWithValue("first", FirstMarker + " ");
                seed.Parameters.AddWithValue("latest", "[user: Kevin]: " + LatestMarker + " what time is it?");
                await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            using var broadcaster = new AssistantDeltaBroadcaster();
            var compaction = new ConversationCompactionMaintenance(configuration, policy, new StaticRuntimeSettingsAccessor(1024),
                adapters, new ProviderCompactionService(policy, new ProviderRegistryStore(configuration), adapters),
                broadcaster, NullLogger<ConversationCompactionMaintenance>.Instance);
            await maintain(() => maintenance.MaintainConversationAsync(owner.Id, conversation, provider,
                    DateTime.UtcNow, TestContext.Current.CancellationToken, activeRun),
                () => compaction.TryMaintainConversationAsync(owner.Id, conversation, activeRun, provider,
                    TestContext.Current.CancellationToken));
            await using var summaries = new NpgsqlCommand("""
                SELECT count(*) FROM tool_executions
                WHERE conversation_id=@conversation AND provider_pair_summary IS NOT NULL
                """, connection);
            summaries.Parameters.AddWithValue("conversation", conversation);
            return (long)(await summaries.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // Deterministic English-like text, so a real tokenizer sees ordinary prose.
    private static string Prose(int bytes)
    {
        string[] words = ["the", "voice", "channel", "music", "queue", "kevin", "asked", "about", "weather",
            "tonight", "please", "play", "something", "calm", "and", "turn", "it", "down", "a", "little",
            "remember", "that", "song", "from", "yesterday", "evening", "while", "we", "were", "talking"];
        var text = new StringBuilder(bytes + 16);
        for (var index = 0; text.Length < bytes; index++)
            text.Append(words[(index * 7 + index / 5) % words.Length]).Append(index % 13 == 12 ? ". " : " ");
        return text.ToString(0, bytes);
    }

    private sealed class SharedHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(5) };
    }

    private sealed class CountingHandler : DelegatingHandler
    {
        private int tokenize;
        private int other;
        private long tokenizeTicks;
        private int largestCount;
        internal int Tokenize => tokenize;
        internal int Other => other;
        internal double TokenizeMilliseconds => TimeSpan.FromTicks(Interlocked.Read(ref tokenizeTicks)).TotalMilliseconds;
        internal int LargestCount => largestCount;

        internal void Reset()
        {
            tokenize = other = largestCount = 0;
            tokenizeTicks = 0;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/v1/tokenize")
            {
                Interlocked.Increment(ref other);
                return await base.SendAsync(request, cancellationToken);
            }
            var clock = Stopwatch.StartNew();
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            Interlocked.Add(ref tokenizeTicks, clock.Elapsed.Ticks);
            Interlocked.Increment(ref tokenize);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.TryGetProperty("count", out var count))
                largestCount = Math.Max(largestCount, count.GetInt32());
            return response;
        }
    }
}
