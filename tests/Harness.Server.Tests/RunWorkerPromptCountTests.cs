using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using Sql = Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

// What a run asks its provider before each chat request (docs/context.md#counts-per-step), against the real TensorFold adapter:
// one exact count, of the prompt it then sends, and metadata only when it is due.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>A TensorFold server that records its calls and counts a prompt as a quarter of its bytes.</summary>
    private sealed class CountingServer(Func<int, string> reply) : IHttpClientFactory
    {
        internal const string Count = "count";
        internal const string Metadata = "metadata";
        internal const string Chat = "chat";
        internal const string Probe = "probe";
        private readonly List<(string Kind, string? Body)> _calls = [];
        private int _chats;
        internal int Window { get; set; } = 1_000_000;
        internal bool FailNextChat { get; set; }
        internal bool FailCounts { get; set; }
        /// <summary>What a reply says its prompt had, given the count. Null: replies say nothing.</summary>
        internal Func<int, long?>? Reports { get; set; }
        internal Func<int, Task>? OnChat { get; set; }

        internal (string Kind, string? Body)[] Take()
        {
            lock (_calls)
            {
                (string, string?)[] taken = [.. _calls];
                _calls.Clear();
                return taken;
            }
        }

        public HttpClient CreateClient(string name) => new(new StubHandler(AnswerAsync));

        private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            var kind = path.EndsWith("/v1/chat/completions", StringComparison.Ordinal) ? Chat
                : path.EndsWith("/v1/tokenize", StringComparison.Ordinal) ? body!.Contains("\"return_prompt\"", StringComparison.Ordinal) ? Probe : Count
                : path.EndsWith("/v1/models", StringComparison.Ordinal) || path.EndsWith("/health", StringComparison.Ordinal) ? Metadata
                : throw new InvalidOperationException($"Unexpected request {path}.");
            lock (_calls) _calls.Add((kind, body));
            switch (kind)
            {
                case Count when FailCounts:
                    return new(HttpStatusCode.ServiceUnavailable);
                case Chat when FailNextChat:
                    FailNextChat = false;
                    return new(HttpStatusCode.ServiceUnavailable);
                // A summary is asked for without a stream.
                case Chat when !body!.Contains("\"stream\":true", StringComparison.Ordinal):
                    return TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = "The user asked for work and reports arrived." } } },
                        usage = new { prompt_tokens = Tokens(body), completion_tokens = 12, total_tokens = Tokens(body) + 12 }
                    }));
                // As the server does, whatever the caller believes its window to be.
                case Chat when Tokens(body!) + Allowance(body!) > Window:
                    return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"The request exceeds the context window.","code":"context_length_exceeded"}}""") };
                case Chat:
                    if (OnChat is not null) await OnChat(_chats + 1);
                    var stream = reply(++_chats);
                    return Sse(HttpStatusCode.OK, Reports?.Invoke(Tokens(body!)) is { } reported
                        ? stream.Replace("data: [DONE]", UsageChunk(reported, 7) + "data: [DONE]", StringComparison.Ordinal) : stream);
                case Metadata:
                    return TensorFoldTestHttpClientFactory.Json(path.EndsWith("/health", StringComparison.Ordinal)
                        ? JsonSerializer.Serialize(new { ok = true, backend = "tensorfold", context_length = Window })
                        : """{"data":[{"id":"test-model"}]}""");
                default:
                    return TensorFoldTestHttpClientFactory.Json(JsonSerializer.Serialize(new
                    {
                        count = Tokens(body!),
                        model = "test-model",
                        context_length = Window,
                        harness_tokenizer_version = 1,
                        // As the server does: only a request that asks for it gets the text back.
                        prompt = kind == Probe ? body : null
                    }));
            }
        }

        internal static int Tokens(string body) => Encoding.UTF8.GetByteCount(Prompt(body)) / 4;

        internal static int Allowance(string body)
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.GetProperty("max_tokens").GetInt32();
        }

        // What the server renders: the tools, if any (a summary has none), and the messages.
        internal static string Prompt(string body)
        {
            using var json = JsonDocument.Parse(body);
            return (json.RootElement.TryGetProperty("tools", out var tools) ? tools.GetRawText() : "") + json.RootElement.GetProperty("messages").GetRawText();
        }
    }

    // One conversation on a TensorFold provider, with the services a deployed run has.
    private sealed class CountingRun(Fixture fixture, CountingServer server)
    {
        private readonly TensorFoldProviderAdapter _adapter = CreateTensorFoldTransportAdapter(server,
            new(Configuration(fixture.ConnectionString), NullLogger<ProviderCallRecorder>.Instance));
        private readonly RuntimeContextStatusService _status = new();
        internal ManualTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);
        internal PromptTokenBounds Bounds => field ??= new(Clock);
        internal RecordingExecRuntime Runtime { get; } = new(Workspace(fixture));
        internal ConversationWakeStore? Wakes { get; set; }
        internal RunProviderPauses? Pauses { get; set; }
        internal SkillStore? Skills { get; set; }
        internal IRuntimeSettingsAccessor Settings { get; set; } = new StaticRuntimeSettingsAccessor(64);
        /// <summary>Without it the start of a run has no size to judge by, as with a provider that keeps its own context.</summary>
        internal bool CompactsConversations { get; set; } = true;
        internal RunWorker.RunClaim? Claim { get; private set; }

        /// <summary>No provider writes summaries until <see cref="UseForSummariesAsync"/>: that choice is for everyone and outlives a case's own user.</summary>
        internal static async Task<CountingRun> CreateAsync(Fixture fixture, CountingServer server)
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                UPDATE providers SET type='tensorfold', configuration=@configuration::jsonb WHERE id=(SELECT provider_id FROM runs WHERE id=@run);
                UPDATE runs SET provider_type='tensorfold', provider_configuration=@configuration::jsonb WHERE id=@run;
                UPDATE provider_defaults SET default_compaction_provider_id=NULL WHERE owner_user_id IS NULL;
                """, connection);
            command.Parameters.AddWithValue("configuration", ThinkingTestConfiguration.Boolean);
            command.Parameters.AddWithValue("run", fixture.RunId);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            return new(fixture, server);
        }

        /// <summary>The run's provider, for everyone, is also the one that writes summaries.</summary>
        internal Task UseForSummariesAsync() => Sql.ExecuteAsync(fixture.ConnectionString, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
                SELECT @id, NULL, 'Summaries '||@id, type, base_url, model, request_timeout_seconds, TRUE, 90, configuration
                FROM providers WHERE id=(SELECT provider_id FROM runs WHERE id=@run);
            INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT DO NOTHING;
            UPDATE provider_defaults SET default_compaction_provider_id=@id WHERE owner_user_id IS NULL;
            """, ("id", Guid.NewGuid()), ("run", fixture.RunId));

        /// <summary>A skill that fits the run's message, delivered with it.</summary>
        internal async Task UseSkillAsync()
        {
            Skills = new(fixture.ConnectionString);
            await Skills.SetModeAsync(fixture.UserId, SkillMode.Active, TestContext.Current.CancellationToken);
            await Skills.CreateUserSkillAsync(fixture.UserId, SkillContractTests.Example, TestContext.Current.CancellationToken);
            await Sql.ExecuteAsync(fixture.ConnectionString, "UPDATE messages SET content='Inspect the zebra archive before extraction' WHERE run_id=@run",
                ("run", fixture.RunId));
        }

        internal async Task ExecuteAsync(CompactionPolicySettings? policy = null)
        {
            policy ??= new();
            var configuration = Configuration(fixture.ConnectionString);
            var adapters = new ProviderAdapterCatalog([_adapter]);
            var summaries = new ProviderCompactionService(policy, new ProviderRegistryStore(configuration), adapters);
            using var broadcaster = new AssistantDeltaBroadcaster();
            Claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, Claim,
                deltaBroadcaster: broadcaster, providerTurnExecutor: _adapter.TurnExecutor, providerPromptMetrics: _adapter,
                providerCapabilities: _adapter.Descriptor.Capabilities, providerDisplayName: "TensorFold", runtimeSettingsAccessor: Settings,
                runtimeContextStatusService: _status, providerRuntimeSystemMessage: _adapter, contextStatusService: new(policy), execRuntime: Runtime, ownerRuntimes: new TestOwnerRuntimes(Runtime),
                timeProvider: new RetryDelayTimeProvider(), conversationWakeStore: Wakes,
                toolPairCompactionMaintenance: new(configuration, policy, adapters, summaries, NullLogger<ToolPairCompactionMaintenance>.Instance, broadcaster, Bounds),
                conversationCompactionMaintenance: !CompactsConversations ? null : new(configuration, policy, Settings, adapters, summaries, broadcaster,
                    NullLogger<ConversationCompactionMaintenance>.Instance, Bounds),
                promptBounds: Bounds, pauses: Pauses, skillStore: Skills);
        }

        internal Task<ConversationContextEstimate?> EstimateAsync(string? draft = null)
        {
            var adapters = new ProviderAdapterCatalog([_adapter]);
            return new ConversationContextService(Configuration(fixture.ConnectionString), adapters, new(adapters), Bounds)
                .EstimateAsync(fixture.ConversationId, fixture.UserId, draft, TestContext.Current.CancellationToken);
        }

        internal async Task QueueAsync(string text)
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                INSERT INTO runs (id, owner_user_id, conversation_id, status) VALUES (@run, @owner, @conversation, 'queued');
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', @text);
                """, connection);
            command.Parameters.AddWithValue("run", Guid.NewGuid());
            command.Parameters.AddWithValue("owner", fixture.UserId);
            command.Parameters.AddWithValue("conversation", fixture.ConversationId);
            command.Parameters.AddWithValue("text", text);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        private static IConfiguration Configuration(string connectionString) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerPromptCountCases
    {
        private static string Command(int call, string command = "printf x") =>
            ToolStream($"call-{call}", ExecTool.Name, JsonSerializer.Serialize(new { command }));

        // Each chat request with the calls before it, in order.
        private static List<(string Chat, (string Kind, string? Body)[] Before)> Steps((string Kind, string? Body)[] calls)
        {
            var steps = new List<(string, (string, string?)[])>();
            var before = new List<(string, string?)>();
            foreach (var call in calls)
                if (call.Kind == CountingServer.Chat)
                {
                    steps.Add((call.Body!, [.. before]));
                    before.Clear();
                }
                else before.Add(call);
            Assert.Empty(before);
            return steps;
        }

        private static void AssertCountsOnlyWhatItSends((string Chat, (string Kind, string? Body)[] Before) step)
        {
            var (kind, body) = Assert.Single(step.Before);
            Assert.Equal(CountingServer.Count, kind);
            Assert.Equal(CountingServer.Prompt(step.Chat), CountingServer.Prompt(body!));
        }

        [PostgreSqlFact]
        public async Task EveryStepCountsExactlyOnceOnThePromptItSends()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat is 4 or 6 ? TextStream("Done.") : Command(chat));
                var run = await CountingRun.CreateAsync(fixture, server);
                // Pressure during the first two results: the first gets a note, the second none, for the reading is much the same.
                run.Runtime.Pressure = new(3_600_000_000, 4_294_967_296, 1, 65, 1);
                await run.ExecuteAsync();

                var steps = Steps(server.Take());
                Assert.Equal(4, steps.Count);
                // Nothing was counted before this conversation's first request: maintenance counts it once, and the request with the
                // run's status is the second. The probe tells, once per provider, where a status may stand.
                Assert.Equal([CountingServer.Metadata, CountingServer.Metadata, CountingServer.Count, CountingServer.Probe, CountingServer.Count],
                    steps[0].Before.Select(call => call.Kind));
                Assert.Equal(CountingServer.Prompt(steps[0].Chat), CountingServer.Prompt(steps[0].Before[^1].Body!));
                Assert.All(steps.Skip(1), AssertCountsOnlyWhatItSends);
                Assert.Contains(ExecutionPressureNotice.NoteKey, steps[1].Chat, StringComparison.Ordinal);
                Assert.Equal(2, steps[3].Chat.Split(ExecutionPressureNotice.NoteKey).Length);
                AssertEachStartsWithTheOneBefore([.. steps.Select(step => step.Chat)]);

                // The next run of the conversation starts from the last count.
                run.Runtime.Pressure = null;
                await run.QueueAsync("And then?");
                await run.ExecuteAsync();
                var next = Steps(server.Take());
                Assert.Equal(2, next.Count);
                Assert.All(next, AssertCountsOnlyWhatItSends);
                Assert.Contains("Context utilization: about ", next[0].Chat, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Too little room for the bound: a note is counted without and with it as before. Compaction is considered at the request whose
        // exact count reaches the trigger, not at the one before, which the bound alone would put past it.
        [PostgreSqlFact]
        public async Task NearTheTriggerTheExactCountsDecide()
        {
            const string Large = "printf 'a%.0s' $(seq 12000)";
            async Task<List<(string Chat, (string Kind, string? Body)[] Before)>> RunAsync(int window, bool summaries = false, Func<int, long?>? reports = null)
            {
                var fixture = await CreateFixture();
                try
                {
                    var server = new CountingServer(chat => chat switch { 1 => Command(1), 2 or 3 => Command(chat, Large), _ => TextStream("Done.") }) { Window = window, Reports = reports };
                    var run = await CountingRun.CreateAsync(fixture, server);
                    if (summaries) await run.UseForSummariesAsync();
                    run.Runtime.Pressure = new(3_600_000_000, 4_294_967_296, 1, 65, 1);
                    await run.ExecuteAsync();
                    return Steps(server.Take());
                }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
            static int[] Counts((string Chat, (string Kind, string? Body)[] Before) step) =>
                [.. step.Before.Where(call => call.Kind == CountingServer.Count).Select(call => CountingServer.Tokens(call.Body!))];

            var roomy = await RunAsync(1_000_000);
            Assert.All(roomy.Skip(1), AssertCountsOnlyWhatItSends);
            var (third, fourth) = (CountingServer.Tokens(roomy[2].Chat), CountingServer.Tokens(roomy[3].Chat));
            var window = (third + fourth) / 2 * 10 / 7;
            var near = await RunAsync(window);
            Assert.Equal(4, near.Count);
            // The runs differ in the status's figures only.
            Assert.All(roomy.Zip(near), pair => Assert.InRange(CountingServer.Tokens(pair.First.Chat) - CountingServer.Tokens(pair.Second.Chat), -8, 8));

            var noted = Counts(near[1]);
            Assert.Equal(2, noted.Length);
            Assert.True(noted[0] < noted[1]);
            Assert.Contains(ExecutionPressureNotice.NoteKey, near[1].Chat, StringComparison.Ordinal);
            Assert.True(CountingServer.Tokens(near[1].Chat) + Large.Length + 12_000 > window * 7 / 10);
            AssertCountsOnlyWhatItSends(near[2]);
            // Compaction measures what it could take out of the fourth.
            Assert.True(Counts(near[3]).Length > 1);

            // Where a provider writes summaries, the fourth request waits for one, and none before it does: also when the chat provider's
            // reports are known to be its counts.
            foreach (var reports in new Func<int, long?>?[] { null, tokens => tokens })
            {
                var summarized = await RunAsync(window, summaries: true, reports);
                Assert.Equal([true, true, true, false, true], summarized.Select(step => step.Chat.Contains("\"stream\":true", StringComparison.Ordinal)));
                Assert.All(near.Take(3).Zip(summarized), pair => Assert.InRange(CountingServer.Tokens(pair.First.Chat) - CountingServer.Tokens(pair.Second.Chat), -8, 8));
                Assert.Contains("The user asked for work and reports arrived.", summarized[4].Chat, StringComparison.Ordinal);
                Assert.True(CountingServer.Tokens(summarized[4].Chat) < window * 7 / 10);
            }
        }

        [PostgreSqlFact]
        public async Task AFailedRequestReadsTheMetadataAgainAndADifferentWindowIsUsedAtOnce()
        {
            var fixture = await CreateFixture();
            try
            {
                CountingServer server = null!;
                server = new CountingServer(chat =>
                {
                    if (chat == 1) server.FailNextChat = true;
                    if (chat == 3) server.Window = 500_000;
                    return chat == 4 ? TextStream("Done.") : Command(chat);
                });
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();
                var steps = Steps(server.Take());
                Assert.Equal(5, steps.Count); // The second request was sent twice.
                AssertCountsOnlyWhatItSends(steps[1]);
                Assert.Empty(steps[2].Before);
                // The failure, and then a count that names another window, each have the metadata read once more.
                Assert.Equal([CountingServer.Metadata, CountingServer.Metadata, CountingServer.Count], steps[3].Before.Select(call => call.Kind));
                Assert.Equal([CountingServer.Count, CountingServer.Metadata, CountingServer.Metadata], steps[4].Before.Select(call => call.Kind));
                Assert.Equal(500_000, (await run.EstimateAsync())!.ContextMaximum);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The provider was seen to report what it counts, so a request with plenty of room does not wait for a count: its reply brings it.
        [PostgreSqlFact]
        public async Task AProviderThatReportsItsCountsIsNotAskedBeforeEachRequest()
        {
            async Task<(List<(string Chat, (string Kind, string? Body)[] Before)> First, List<(string Chat, (string Kind, string? Body)[] Before)> Second)> RunAsync(
                Func<int, long?>? reports)
            {
                var fixture = await CreateFixture();
                try
                {
                    var server = new CountingServer(chat => chat switch
                    {
                        2 => ToolStream("call-2", ContextTools.StatusName, "{}"),
                        4 or 6 => TextStream("Done."),
                        _ => Command(chat)
                    })
                    { Reports = reports };
                    var run = await CountingRun.CreateAsync(fixture, server);
                    await run.ExecuteAsync();
                    var first = Steps(server.Take());
                    await run.QueueAsync("And then?");
                    await run.ExecuteAsync();
                    return (first, Steps(server.Take()));
                }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }

            var reported = await RunAsync(tokens => tokens);
            Assert.Equal(CountingServer.Count, reported.First[0].Before[^1].Kind);
            Assert.All(reported.First.Skip(1).Concat(reported.Second), step => Assert.Empty(step.Before));
            AssertEachStartsWithTheOneBefore([.. reported.First.Concat(reported.Second).Select(step => step.Chat)]);
            // A tool of the same step reads the exact size of the request it came from.
            using (var next = JsonDocument.Parse(reported.First[2].Chat))
            using (var result = JsonDocument.Parse(next.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!))
                Assert.Equal(CountingServer.Tokens(reported.First[1].Chat), result.RootElement.GetProperty("measurement").GetProperty("prompt_usage").GetInt32());
            Assert.Contains("Context utilization: about ", reported.Second[0].Chat, StringComparison.Ordinal);

            // Reports of something else (here, of what was not cached), or none, never stand for a count, and the requests are the same.
            foreach (var other in new Func<int, long?>?[] { tokens => tokens - 100, null })
            {
                var counted = await RunAsync(other);
                Assert.All(counted.First.Skip(1).Concat(counted.Second), AssertCountsOnlyWhatItSends);
                Assert.All(reported.First.Concat(reported.Second).Zip(counted.First.Concat(counted.Second)), pair =>
                {
                    Assert.InRange(CountingServer.Tokens(pair.First.Chat) - CountingServer.Tokens(pair.Second.Chat), -8, 8);
                    // The bound costs the reply less than a hundredth of its allowance here, never a tenth.
                    Assert.InRange(CountingServer.Allowance(pair.First.Chat), CountingServer.Allowance(pair.Second.Chat) * 99L / 100, CountingServer.Allowance(pair.Second.Chat) + 8L);
                });
            }
        }

        // A report that cannot be right, and then none: the request after each is counted again, and one good report is enough to go on.
        [PostgreSqlFact]
        public async Task AMissingOrImpossibleReportBringsTheCountBack()
        {
            var fixture = await CreateFixture();
            try
            {
                var replies = 0;
                var server = new CountingServer(chat => chat == 7 ? TextStream("Done.") : Command(chat))
                {
                    Reports = tokens => ++replies switch { 2 => tokens * 50L, 5 => null, _ => tokens }
                };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();
                var steps = Steps(server.Take());
                Assert.Equal(7, steps.Count);
                Assert.Equal([1, 0, 1, 0, 0, 1, 0], steps.Select(step => Math.Min(1, step.Before.Length)));
                AssertCountsOnlyWhatItSends(steps[2]);
                AssertCountsOnlyWhatItSends(steps[5]);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The server came back with a smaller window, which only a count or a refusal shows: the request is counted and admitted again.
        [PostgreSqlFact]
        public async Task ARefusedRequestThatWentWithoutACountIsCountedAndAdmittedAgain()
        {
            var fixture = await CreateFixture();
            try
            {
                CountingServer server = null!;
                server = new CountingServer(chat =>
                {
                    if (chat == 2) server.Window = 500_000;
                    return chat == 4 ? TextStream("Done.") : Command(chat);
                }) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();
                var steps = Steps(server.Take());
                Assert.Equal(5, steps.Count);
                Assert.Empty(steps[2].Before);
                Assert.True(CountingServer.Allowance(steps[2].Chat) > server.Window);
                Assert.Equal(CountingServer.Prompt(steps[2].Chat), CountingServer.Prompt(steps[3].Chat));
                Assert.Equal(CountingServer.Prompt(steps[3].Chat), CountingServer.Prompt(Assert.Single(steps[3].Before, call => call.Kind == CountingServer.Count).Body!));
                Assert.True(CountingServer.Allowance(steps[3].Chat) < server.Window);
                Assert.Empty(steps[4].Before);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // After a failed call the server may have another model: its reports stand for counts only once they were one again.
        [PostgreSqlFact]
        public async Task AProviderThatFailedACallIsCountedAgain()
        {
            var fixture = await CreateFixture();
            try
            {
                CountingServer server = null!;
                server = new CountingServer(chat =>
                {
                    if (chat == 2) server.FailNextChat = true;
                    return chat == 5 ? TextStream("Done.") : Command(chat);
                }) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();
                var steps = Steps(server.Take());
                // The third request was sent twice.
                Assert.Equal([true, false, false, false, true, false], steps.Select(step => step.Before.Any(call => call.Kind == CountingServer.Count)));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        private static async Task<(int Reads, int Counts)> CostAsync(CountingRun run, CountingServer server)
        {
            using var usage = new NpgsqlUsage();
            await run.ExecuteAsync();
            return (usage.Operations.Count(statement => statement.Contains(HarnessReasoningReplaySql.ToolReference("te"), StringComparison.Ordinal)
                    || statement.Contains(HarnessReasoningReplaySql.ToolReference("tool_executions"), StringComparison.Ordinal)),
                server.Take().Count(call => call.Kind == CountingServer.Count));
        }

        // Three times before: once for each kind of maintenance, which then mostly had nothing to do, and once for the run.
        [PostgreSqlFact]
        public async Task ARunWithRoomReadsItsConversationOnceAndIsCountedOnceAnew()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat is 3 or 4 or 5 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);

                // The second count is of the prompt with the run's status, until the provider's reports are known to be its counts.
                Assert.Equal((1, 2), await CostAsync(run, server));
                await run.QueueAsync("And then?");
                Assert.Equal((1, 0), await CostAsync(run, server));

                // Nothing is known of the conversation any more, as after an hour: one count, and the reports still stand.
                run.Clock.Advance(TimeSpan.FromMinutes(61));
                await run.QueueAsync("And now?");
                Assert.Equal((1, 1), await CostAsync(run, server));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Without a size to judge by, the maintenance looks first and the run then reads once, as before.
        [PostgreSqlFact]
        public async Task ARunThatCannotTellItsRoomIsMaintainedBeforeItsConversationIsRead()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat == 2 ? TextStream("Done.") : Command(chat));
                var run = await CountingRun.CreateAsync(fixture, server);
                run.CompactsConversations = false;
                Assert.Equal(2, (await CostAsync(run, server)).Reads);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The start's own count is of the conversation with the guidance it gets back, as maintenance counts it.
        [PostgreSqlFact]
        public async Task TheCountThatDecidesOnMaintenanceIncludesTheGuidanceThatReturns()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat is 2 or 3 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.UseSkillAsync();
                await run.ExecuteAsync();
                server.Take();

                // As after a restart: nothing is known of the conversation.
                var restarted = await CountingRun.CreateAsync(fixture, server);
                restarted.Skills = run.Skills;
                await restarted.QueueAsync("And then?");
                await restarted.ExecuteAsync();
                var first = server.Take().First(call => call.Kind == CountingServer.Count);
                Assert.Contains("[Harness procedural guidance:", first.Body, StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Housekeeping at the start of a run is not the person's concern: its failure is logged, and the run goes on.
        [PostgreSqlFact]
        public async Task ARunGoesOnWhenOldPayloadsCannotBeRetired()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat is 2 or 3 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();
                await Sql.ExecuteAsync(fixture.ConnectionString, $"""
                    UPDATE tool_executions SET provider_pair_summary='Printed x.', provider_pair_summarized_at=old.at, provider_pair_compacted_at=old.at
                    FROM (SELECT clock_timestamp() - interval '121 days' AS at) old WHERE run_id='{fixture.RunId}';
                    CREATE FUNCTION refuse_retirement() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
                    CREATE TRIGGER refuse_retirement BEFORE UPDATE ON tool_executions FOR EACH ROW
                        WHEN (NEW.raw_payload_retired_at IS NOT NULL) EXECUTE FUNCTION refuse_retirement();
                    """);
                await run.QueueAsync("And then?");
                await run.ExecuteAsync();
                Assert.Equal(2L, await Sql.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM runs WHERE conversation_id=@id AND status='succeeded'", ("id", fixture.ConversationId)));
                Assert.Equal(0L, await Sql.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM tool_executions WHERE conversation_id=@id AND raw_payload_retired_at IS NOT NULL", ("id", fixture.ConversationId)));
            }
            finally
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, "DROP FUNCTION IF EXISTS refuse_retirement() CASCADE");
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Whether anything was read since the message sent to the run had joined it.
        private sealed class SettingsAfterMessages(Fixture fixture) : IRuntimeSettingsAccessor
        {
            private readonly StaticRuntimeSettingsAccessor _settings = new(64);
            internal bool Joined { get; private set; }

            public async Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
            {
                if (await Sql.ScalarAsync<bool>(fixture.ConnectionString,
                    "SELECT EXISTS (SELECT 1 FROM run_steering_requests WHERE run_id=@run AND delivery_status='delivered')", ("run", fixture.RunId)))
                    Joined = true;
                return await _settings.GetAsync(cancellationToken);
            }
        }

        // Whoever switches something and then writes to the run means the request that has the message.
        [PostgreSqlFact]
        public async Task WhatARequestDependsOnIsReadAfterTheMessageThatJoinsIt()
        {
            var fixture = await CreateFixture();
            try
            {
                var settings = new SettingsAfterMessages(fixture);
                var server = new CountingServer(chat => chat == 3 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                run.Settings = settings;
                var joined = new List<bool>();
                server.OnChat = async chat =>
                {
                    joined.Add(settings.Joined);
                    if (chat == 2)
                        await Sql.ExecuteAsync(fixture.ConnectionString, """
                            INSERT INTO run_steering_requests (id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status)
                            VALUES (gen_random_uuid(), @owner, @conversation, @run, 'joins', 'Only the first bed.', 'boundary', 'pending');
                            """, ("owner", fixture.UserId), ("conversation", fixture.ConversationId), ("run", fixture.RunId));
                };
                await run.ExecuteAsync();
                Assert.Contains("Only the first bed.", server.Take().Last(call => call.Kind == CountingServer.Chat).Body, StringComparison.Ordinal);
                Assert.Equal([false, false, true], joined);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A step whose guidance the model already has searches the library once and writes nothing for it.
        [PostgreSqlFact]
        public async Task AStepWithKnownGuidanceReadsOnceWhatItNeedsAndLocksNothing()
        {
            var fixture = await CreateFixture();
            try
            {
                using var usage = new NpgsqlUsage();
                var before = new List<int>();
                var server = new CountingServer(chat => chat > 6 ? TextStream("Done.") : Command(chat, $"printf {chat}"))
                {
                    Reports = tokens => tokens,
                    OnChat = _ => { before.Add(usage.Operations.Count); return Task.CompletedTask; }
                };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.UseSkillAsync();
                await run.ExecuteAsync();

                Assert.Equal(7, before.Count);
                Assert.Equal(1L, await Sql.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM skill_context_deliveries WHERE run_id=@run AND status='accepted'", ("run", fixture.RunId)));
                // From the second request on: the first reply is what accepts the guidance.
                for (var step = 1; step < 6; step++)
                {
                    var statements = usage.Operations.Skip(before[step]).Take(before[step + 1] - before[step]).ToArray();
                    int Count(string text) => statements.Count(statement => statement.Contains(text, StringComparison.Ordinal));
                    Assert.Equal((1, 1, 1), (Count("WITH terms AS MATERIALIZED"), Count("SELECT settings.mode,"), Count("WITH candidates AS (")));
                    Assert.Equal((0, 0), (Count("FOR SHARE"), Count("INSERT INTO skill_context_deliveries")));
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The guidance of earlier runs is put back after the run has looked whether there is room for its conversation.
        [PostgreSqlFact]
        public async Task ARunAfterOneWithGuidanceStartsWithoutACount()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat is 3 or 5 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.UseSkillAsync();
                await run.ExecuteAsync();
                Assert.Contains("[Harness procedural guidance:", server.Take()[^1].Body, StringComparison.Ordinal);

                await run.QueueAsync("And then?");
                await run.ExecuteAsync();
                var steps = Steps(server.Take());
                Assert.Equal(2, steps.Count);
                Assert.All(steps, step => Assert.Empty(step.Before));
                Assert.All(steps, step => Assert.Contains("[Harness procedural guidance:", step.Chat, StringComparison.Ordinal));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ARunWhoseConversationNeedsMaintenanceStillStartsWithIt()
        {
            var fixture = await CreateFixture();
            try
            {
                // Runs of three commands with much output and a reply.
                var server = new CountingServer(chat => chat % 4 == 0 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();

                // A failure of an earlier maintenance is resolved by the next one that has nothing to do.
                var scope = await Sql.ScalarAsync<Guid>(fixture.ConnectionString, "SELECT execution_scope_id FROM runs WHERE id=@id", ("id", fixture.RunId));
                foreach (var kind in new[] { "toolPair", "conversation" })
                    await ConversationMaintenanceFailures.RecordAsync(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, scope, kind,
                        "summarization", null, new InvalidOperationException("The summary was empty."), TestContext.Current.CancellationToken);
                await run.QueueAsync("And then?");
                await run.ExecuteAsync();
                Assert.Equal(2L, await Sql.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT count(*) FROM conversation_maintenance_failures WHERE execution_scope_id=@id AND state='resolved'", ("id", scope)));
                await run.QueueAsync("And after that?");
                await run.ExecuteAsync();
                var requests = Chats();
                Assert.All(requests, request => Assert.Contains("\"stream\":true", request, StringComparison.Ordinal));

                // At the trigger: the history is summarized before the run's first request, which has the summary.
                await Sql.ExecuteAsync(fixture.ConnectionString,
                    "UPDATE tool_executions SET provider_result_content=repeat('word ', 8000) WHERE conversation_id=@id", ("id", fixture.ConversationId));
                var trigger = 9 * 8000 * 5 / 4;
                server.Window = trigger * 10 / 7;
                run = await CountingRun.CreateAsync(fixture, server);
                await run.UseForSummariesAsync();
                await run.QueueAsync("And now?");
                await run.ExecuteAsync();
                requests = Chats();
                Assert.DoesNotContain("\"stream\":true", requests[0], StringComparison.Ordinal);
                var first = requests.First(request => request.Contains("\"stream\":true", StringComparison.Ordinal));
                Assert.Contains("The user asked for work and reports arrived.", first, StringComparison.Ordinal);
                Assert.True(CountingServer.Tokens(first) < trigger);

                string[] Chats() => [.. server.Take().Where(call => call.Kind == CountingServer.Chat).Select(call => call.Body!)];
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Whoever changes the run's row (a steering message, a cancellation) then holds up no step, and the step writes nothing.
        [PostgreSqlFact]
        public async Task AStepWithNothingDueDoesNotLockTheRun()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                using var signal = new ConversationWakeSignal();
                var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), signal);
                await using var other = new NpgsqlConnection(fixture.ConnectionString);
                await other.OpenAsync(deadline.Token);
                await using var transaction = await other.BeginTransactionAsync(deadline.Token);
                await using var hold = new NpgsqlCommand("SELECT id FROM runs WHERE id=@id FOR UPDATE", other, transaction);
                hold.Parameters.AddWithValue("id", claim.Id);
                Assert.Equal(claim.Id, await hold.ExecuteScalarAsync(deadline.Token));
                Assert.Null(await wakes.TryDeliverAtProviderBoundaryAsync(claim, DateTime.UtcNow, deadline.Token));
                Assert.Null(await RunSteeringStore.DeliverAtBoundaryAsync(fixture.ConnectionString, claim, deadline.Token));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The statistics of a call are written beside the run, and an ended run has all of them.
        [PostgreSqlFact]
        public async Task AnEndedRunHasTheStatisticsAndTheUsageOfAllItsCalls()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat == 4 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                var saved = new List<long>();
                server.OnChat = async _ => saved.Add(await Sql.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT COALESCE(prompt_tokens, 0) FROM runs WHERE id=@id", ("id", fixture.RunId)));
                await run.ExecuteAsync();
                var prompts = server.Take().Where(call => call.Kind == CountingServer.Chat).Select(call => (long)CountingServer.Tokens(call.Body!)).ToArray();
                Assert.Equal(4, prompts.Length);
                Assert.Equal([0, prompts[0], prompts[0] + prompts[1], prompts[0] + prompts[1] + prompts[2]], saved);
                Assert.Equal(prompts.Sum(), await Sql.ScalarAsync<long>(fixture.ConnectionString,
                    "SELECT prompt_tokens FROM runs WHERE id=@id", ("id", fixture.RunId)));
                Assert.Equal(prompts.Sum(), await Sql.ScalarAsync<decimal>(fixture.ConnectionString,
                    "SELECT sum(input_tokens) FROM provider_calls WHERE owner_user_id=@id AND outcome='succeeded'", ("id", fixture.UserId)));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The provider's work is the run's also when the database refuses the calls that came with it.
        [PostgreSqlFact]
        public async Task TheUsageOfAReplyWhoseCallsCannotBeSavedIsKept()
        {
            var fixture = await CreateFixture();
            try
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, """
                    CREATE FUNCTION refuse_calls() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
                    CREATE TRIGGER refuse_calls BEFORE INSERT ON tool_executions FOR EACH ROW EXECUTE FUNCTION refuse_calls();
                    """);
                var server = new CountingServer(chat => Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                Assert.Equal("refused", (await Assert.ThrowsAsync<PostgresException>(() => run.ExecuteAsync())).MessageText);
                Assert.Equal((long)CountingServer.Tokens(Assert.Single(server.Take(), call => call.Kind == CountingServer.Chat).Body!),
                    await Sql.ScalarAsync<long>(fixture.ConnectionString, "SELECT COALESCE(prompt_tokens, 0) FROM runs WHERE id=@id", ("id", fixture.RunId)));
            }
            finally
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, "DROP FUNCTION IF EXISTS refuse_calls() CASCADE");
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // The writing of a call's statistics takes half a second here. A run that ends with a question has them when it is seen to end.
        [PostgreSqlFact]
        public async Task ARunThatEndsWithAQuestionHasTheStatisticsOfItsCall()
        {
            var fixture = await CreateFixture();
            try
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, """
                    CREATE TABLE statistics_at_end (calls bigint);
                    CREATE FUNCTION write_slowly() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(0.5); RETURN NEW; END $$;
                    CREATE TRIGGER write_slowly BEFORE INSERT ON provider_calls FOR EACH ROW EXECUTE FUNCTION write_slowly();
                    CREATE FUNCTION count_statistics() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$ BEGIN
                        INSERT INTO statistics_at_end SELECT count(*) FROM provider_calls WHERE owner_user_id=NEW.owner_user_id; RETURN NEW; END $$;
                    CREATE TRIGGER count_statistics AFTER UPDATE OF status ON runs FOR EACH ROW WHEN (NEW.status='succeeded') EXECUTE FUNCTION count_statistics();
                    """);
                var server = new CountingServer(_ => ToolStream("ask", AskUserTool.Name,
                    """{"prompt":"Which bed?","choices":[{"label":"First"},{"label":"Second"}],"allow_custom_response":true}"""));
                var run = await CountingRun.CreateAsync(fixture, server);
                await run.ExecuteAsync();
                Assert.Equal(1L, await Sql.ScalarAsync<long>(fixture.ConnectionString, "SELECT calls FROM statistics_at_end"));
            }
            finally
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, """
                    DROP FUNCTION IF EXISTS write_slowly() CASCADE;
                    DROP FUNCTION IF EXISTS count_statistics() CASCADE;
                    DROP TABLE IF EXISTS statistics_at_end;
                    """);
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // The look at the run's authority comes last: nothing that can take long stands between it and the request.
        [PostgreSqlFact]
        public async Task ARunCancelledWhileStatisticsAreWrittenSendsNothingMore()
        {
            var fixture = await CreateFixture();
            try
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, """
                    CREATE FUNCTION write_slowly() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$ BEGIN
                        PERFORM pg_sleep(0.5);
                        UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE owner_user_id=NEW.owner_user_id AND status='running';
                        RETURN NEW; END $$;
                    CREATE TRIGGER write_slowly BEFORE INSERT ON provider_calls FOR EACH ROW EXECUTE FUNCTION write_slowly();
                    """);
                var server = new CountingServer(chat => chat == 2 ? TextStream("Done.") : Command(chat));
                var run = await CountingRun.CreateAsync(fixture, server);
                await Assert.ThrowsAnyAsync<Exception>(() => run.ExecuteAsync());
                Assert.Single(server.Take(), call => call.Kind == CountingServer.Chat);
            }
            finally
            {
                await Sql.ExecuteAsync(fixture.ConnectionString, "DROP FUNCTION IF EXISTS write_slowly() CASCADE");
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // While a run works, the browser's question costs the provider nothing: it is told about the run's latest request.
        [PostgreSqlFact]
        public async Task TheContextEstimateOfAWorkingRunAsksTheProviderNothing()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat == 3 ? TextStream("Done.") : Command(chat)) { Reports = tokens => tokens };
                var run = await CountingRun.CreateAsync(fixture, server);
                var estimates = new List<(int Tokens, ConversationContextEstimate Estimate, ConversationContextEstimate Draft)>();
                server.OnChat = async _ =>
                {
                    var request = server.Take().Last(call => call.Kind == CountingServer.Chat).Body!;
                    estimates.Add((CountingServer.Tokens(request), (await run.EstimateAsync())!, (await run.EstimateAsync("What about this one, then?"))!));
                    Assert.Empty(server.Take());
                };
                await run.ExecuteAsync();
                Assert.Equal([false, true, true], estimates.Select(item => item.Estimate.Estimated)); // The first request was counted.
                Assert.All(estimates, item =>
                {
                    Assert.InRange(item.Estimate.CurrentPromptTokens, item.Tokens, item.Tokens * 102 / 100);
                    Assert.True(item.Draft.Estimated);
                    Assert.InRange(item.Draft.CandidateMessageTokens, 5, 15);
                    Assert.Equal(item.Estimate.CurrentPromptTokens + item.Draft.CandidateMessageTokens, item.Draft.PromptTokens);
                });

                server.OnChat = null;
                var idle = (await run.EstimateAsync())!;
                Assert.False(idle.Estimated);
                Assert.Equal(CountingServer.Tokens(Assert.Single(server.Take(), call => call.Kind == CountingServer.Count).Body!), idle.CurrentPromptTokens);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TheContextEstimateIsExactAndReusesTheRunsCountOfTheSamePrompt()
        {
            var fixture = await CreateFixture();
            try
            {
                var server = new CountingServer(chat => chat == 3 ? TextStream("Done.") : Command(chat));
                var run = await CountingRun.CreateAsync(fixture, server);
                var estimates = 0;
                server.OnChat = async _ =>
                {
                    // The browser asks right after each tool result, while the next request is under way.
                    var request = server.Take().Last(call => call.Kind == CountingServer.Chat).Body!;
                    var estimate = (await run.EstimateAsync())!;
                    Assert.Equal(CountingServer.Tokens(request), estimate.CurrentPromptTokens);
                    Assert.Empty(server.Take());
                    estimates++;
                };
                await run.ExecuteAsync();
                Assert.Equal(3, estimates);
                server.Take();

                // The finished conversation has one message more than its last request.
                var idle = (await run.EstimateAsync())!;
                var counted = Assert.Single(server.Take(), call => call.Kind == CountingServer.Count);
                Assert.Equal(CountingServer.Tokens(counted.Body!), idle.CurrentPromptTokens);
                // Asked again, only a draft needs a count.
                Assert.Equal(idle, await run.EstimateAsync());
                Assert.Empty(server.Take());
                var draft = (await run.EstimateAsync("What about this?"))!;
                Assert.Equal(CountingServer.Tokens(Assert.Single(server.Take()).Body!), draft.PromptTokens);
                Assert.Equal(idle.CurrentPromptTokens, draft.CurrentPromptTokens);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
