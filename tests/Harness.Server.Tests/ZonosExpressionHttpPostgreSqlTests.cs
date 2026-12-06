using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    // Opt-in only. The real model and Zonos HTTP endpoints receive synthetic text. The real voice worker
    // prepares and claims the reply in the disposable test DB; no bridge, account network, or speaker is used.
    public sealed class ZonosExpressionHttpPostgreSqlCases(ITestOutputHelper output)
    {
        private const string Profile = "claudia";
        private const int ProfileSeed = 1110;
        private const string Jev2Model = "jev-style-2b-decision-v4";
        private const int MaximumDecisionBytes = 64 * 1024;
        private static readonly Uri ZonosUrl = new("http://192.168.1.50:8007");
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private static readonly Scenario[] Scenarios =
        [
            new("warmup", "Nova, Did the little airport reopen?",
                "The little airport reopened this morning.", "The first flight arrived just before noon."),
            new("celebrate", "Nova, We finally got approval for the community garden!",
                "That's fantastic news for the community garden!", "Let's tell the volunteers who helped make it happen."),
            new("comfort", "Nova, My old dog died yesterday, and I'm really struggling.",
                "I'm sorry you lost such a good friend.", "It's okay to miss him and take today slowly."),
            new("plain", "Nova, Where should I leave the printed schedule?",
                "Please put the schedule on the front table.", "Everyone can pick up a copy when they arrive.")
        ];
        // The frozen whole-reply fixtures use the original admitted text without a name prefix.
        private static readonly Scenario[] Jev2Scenarios =
        [
            Scenarios[0],
            new("CH11", "This is the slow version of the training demonstration. Stay patient and precise through both the observation and the suggested check.",
                "I can’t tell which button moved.", "Let’s check the labels together.", Jev2Applies: true),
            new("CH14", "I’m worried about the message and could use your patience from the start. Please speak reassuringly throughout.",
                "The message arrived a minute ago.", "We can read it whenever you feel ready.", Jev2Applies: true),
            new("CH15", "This is the selected pair of lines for my transcription test. Please read both with the same ordinary delivery.",
                "The message arrived a minute ago.", "We can read it whenever you feel ready.", Jev2Applies: false)
        ];

        [Fact]
        public async Task Jev2BenchmarkRetainsPinnedContractAndExactTwoChunkBoundaries()
        {
            await LoadJev2ContractAsync(TestContext.Current.CancellationToken);
            foreach (var scenario in Jev2Scenarios)
                Assert.Equal(new[] { scenario.First, scenario.Second },
                    ChannelVoiceOutboxWorker.Pieces($"{scenario.First} {scenario.Second}"));
        }

        [Theory]
        [InlineData("http://127.0.0.1:46231/")]
        [InlineData("http://localhost:46231/")]
        [InlineData("https://[::1]:46231/")]
        public void BenchmarkAcceptsAnExplicitLoopbackOrigin(string configured)
        {
            Assert.Equal(ZonosUrl, ReadZonosUrl(null, jev2: false));
            Assert.Equal(new Uri(configured), ReadZonosUrl(configured, jev2: true));
            Assert.Equal(new Uri(configured), ReadZonosUrl(configured, jev2: false));
        }

        [Theory]
        [InlineData("http://192.168.1.50:8007/")]
        [InlineData("http://localhost.example:46231/")]
        [InlineData("http://user@localhost:46231/")]
        [InlineData("http://localhost:46231/other")]
        [InlineData("http://localhost:46231/?query")]
        [InlineData("http://localhost:46231/#fragment")]
        [InlineData("file:///tmp/")]
        [InlineData("")]
        public void BenchmarkRejectsAnOverrideOutsideTheLoopbackOrigin(string configured)
            => Assert.Throws<ArgumentException>(() => ReadZonosUrl(configured, jev2: false));

        [Fact]
        public void Jev2BenchmarkRequiresExplicitZonosAndNativeDecisionRoutes()
        {
            Assert.Throws<ArgumentException>(() => ReadZonosUrl(null, jev2: true));
            Assert.Equal(ZonosUrl, ReadZonosUrl("http://192.168.1.50:8007", jev2: true));
            Assert.Throws<ArgumentException>(() => ReadZonosUrl("http://192.168.1.51:8007", jev2: true));
            const string local = "http://127.0.0.1:41225/v1/systemone";
            Assert.Equal(local, ReadJev2DecisionUrl(local));
            Assert.Throws<ArgumentException>(() => ReadJev2DecisionUrl("http://192.168.1.50:41225/v1/systemone"));
            Assert.Throws<ArgumentException>(() => ReadJev2DecisionUrl("http://localhost:41225/v1/score"));
        }

        [Fact]
        public async Task PairedSyntheticRepliesThroughRealDecisionAndZonosHttp()
        {
            var configuredReport = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_REPORT_DIR");
            if (string.IsNullOrWhiteSpace(configuredReport))
                Assert.Skip("Set HARNESS_TEST_ZONOS_EXPRESSION_REPORT_DIR during an exclusive synthetic Zonos slot.");
            // Check the explicit transport before the test database fixture can create its per-class schema.
            var db = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HARNESS_TEST_POSTGRES") ?? "");
            Assert.Equal("harness_test", db.Database);
            Assert.Contains(db.Host, new[] { "127.0.0.1", "localhost", "::1" });
            var variant = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_VARIANT") ?? "canonical";
            Assert.Contains(variant, new[] { "canonical", "jev2" });
            var jev2 = variant == "jev2";
            var configuredModel = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_MODEL");
            var model = configuredModel ?? (jev2 ? Jev2Model : null);
            Assert.False(string.IsNullOrWhiteSpace(model), "Set HARNESS_TEST_ZONOS_EXPRESSION_MODEL.");
            if (jev2)
            {
                Assert.Equal(Jev2Model, model);
                Assert.True(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_CALIBRATION_JSON")),
                    "The jev2 benchmark uses its fixed embedded calibration.");
            }
            var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_ENDPOINT");
            Assert.False(string.IsNullOrWhiteSpace(endpoint), "Set HARNESS_TEST_ZONOS_EXPRESSION_ENDPOINT.");
            if (jev2) endpoint = ReadJev2DecisionUrl(endpoint!);
            var zonosUrl = ReadZonosUrl(Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_ZONOS_URL"), jev2);
            var scenarioSet = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_SCENARIOS") ?? "default";
            Assert.Contains(scenarioSet, new[] { "default", "jev2-eval" });
            var scenarios = scenarioSet == "jev2-eval" ? Jev2Scenarios : Scenarios;
            var mode = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_MODE") ?? "serial";
            Assert.Contains(mode, new[] { "serial", "concurrent" });
            var concurrent = mode == "concurrent";
            var passes = 2;
            if (Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_PASSES") is { } configuredPasses)
            {
                Assert.True(int.TryParse(configuredPasses, NumberStyles.None, CultureInfo.InvariantCulture, out passes));
                Assert.InRange(passes, 2, 10);
                Assert.Equal(0, passes % 2);
            }
            if (concurrent) Assert.Equal(2, passes);
            var report = Path.GetFullPath(configuredReport!);
            Assert.False(Directory.Exists(report), "The report directory must be new.");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(report);
            else Directory.CreateDirectory(report, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var token = TestContext.Current.CancellationToken;
            await using var results = new FileStream(Path.Combine(report, "trials.jsonl"), FileMode.CreateNew, FileAccess.Write);
            await using var writer = new StreamWriter(results);
            using var writing = new SemaphoreSlim(1);
            using var clients = new MeasuringClients(jev2);
            var speech = new ProviderSpeechService(
                new SpeechRegistry(new(Guid.NewGuid(), null, "Synthetic Zonos", ProviderTypes.OpenAiTextToSpeech,
                    zonosUrl, "tts-1", TimeSpan.FromSeconds(8), true, 0,
                    ConfigurationJson: JsonSerializer.Serialize(new { defaultVoice = Profile, zonosExpression = true }, Json))),
                new ProviderAdapterCatalog([new OpenAiTextToSpeechProviderAdapter(new(clients))]));
            var settings = new Dictionary<string, string?>
            {
                ["Channels:VoiceExpression:Endpoint"] = endpoint,
                ["Channels:VoiceExpression:Model"] = configuredModel,
                ["Channels:VoiceExpression:Variant"] = variant,
                ["Channels:VoiceExpression:MaxConcurrentDecisions"] = "1",
            };
            var contract = jev2 ? await LoadJev2ContractAsync(token) : null;
            var (calibrationSha256, expectedQuestionsSha256) = contract is null
                ? await ApplyCalibrationAsync(settings, token) : (contract.CalibrationHash, contract.QuestionsHash);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var concurrentConfiguration = new ConfigurationBuilder().AddInMemoryCollection(settings)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Channels:VoiceExpression:MaxConcurrentDecisions"] = "2" }).Build();
            var questionsSha256 = contract?.QuestionsHash
                ?? Convert.ToHexStringLower(SHA256.HashData(await ReadDecisionResourceAsync("VoiceExpressionQuestions.json", token)));
            if (expectedQuestionsSha256 is not null) Assert.Equal(expectedQuestionsSha256, questionsSha256);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                type = "intent",
                version = 2,
                mode,
                variant,
                scenarioSet,
                zonosTransport = zonosUrl.IsLoopback ? "explicit loopback" : "established synthetic host",
                decisionProbe = jev2 ? "first-audio estimate includes buffering and copying the bounded model response once for offline validation" : null,
                independentDeliveriesPerArm = concurrent ? 2 : 1,
                decisionSlotsCompared = concurrent ? new[] { 1, 2 } : new[] { 1 },
                capturedAt = DateTimeOffset.UtcNow,
                model,
                questionsSha256,
                calibrationSha256,
                calibrationScope = jev2 ? "fixed embedded jev2 contract" :
                    calibrationSha256 is null ? "application defaults" : "explicit Channels:VoiceExpression:Calibration override",
                voice = Profile,
                profileSeed = ProfileSeed,
                seedSource = "Zonos profile default; application request has no seed override",
                onset = "First two consecutive 20 ms mono PCM16 windows at or above -40 dBFS RMS; simulated zero bridge delay",
                measuredFrom = concurrent
                    ? "both claimed deliveries reaching first spool preparation, before decision or synthesis requests"
                    : "per-delivery benchmark entry before constructing the recording player and invoking the claimed worker",
                measuredCohorts = concurrent ? scenarios.Length - 1 : passes * (scenarios.Length - 1),
                order = "rotating the arm order per cohort; one warmup cohort reported separately",
            }, Json));
            await writer.FlushAsync(token);

            await WithVoiceFixtureAsync("zonos-http-benchmark", async voice =>
            {
                var selector = new VoiceExpressionSelector(configuration, clients, voice.Outbox);
                if (concurrent)
                    await WithVoiceFixtureAsync("zonos-http-overlap", second => RunPairsAsync(voice, second, selector,
                        new VoiceExpressionSelector(concurrentConfiguration, clients, voice.Outbox)), coalescing: false);
                else
                    await RunPairsAsync(voice, null, selector, null);
            }, coalescing: false);
            output.WriteLine("Synthetic Zonos application-path evidence written to {0}.", report);

            async Task RunPairsAsync(VoiceFixture voice, VoiceFixture? secondVoice, VoiceExpressionSelector selector,
                VoiceExpressionSelector? twoSlots)
            {
                var usedContexts = new HashSet<string>(StringComparer.Ordinal);
                var pair = 0;
                var steeredMeasured = 0;
                var arms = twoSlots is null
                    ? new (string Name, VoiceExpressionSelector? Selector)[] { ("baseline", null), ("candidate", selector) }
                    : new (string Name, VoiceExpressionSelector? Selector)[] { ("baseline", null), ("max1", selector), ("max2", twoSlots) };
                var measuredScenarios = Enumerable.Range(0, twoSlots is null ? passes : 1).SelectMany(_ => scenarios.Skip(1));
                foreach (var scenario in scenarios.Take(1).Concat(measuredScenarios))
                {
                    var secondScenario = scenarios[1 + pair % (scenarios.Length - 1)];
                    var trials = new Dictionary<string, Trial[]>(StringComparer.Ordinal);
                    for (var offset = 0; offset < arms.Length; offset++)
                    {
                        var arm = arms[(offset + pair) % arms.Length];
                        trials.Add(arm.Name, await RunArmAsync(arm.Name, arm.Selector));
                    }
                    var baseline = trials["baseline"];
                    for (var lane = 0; lane < baseline.Length; lane++)
                    {
                        var currentScenario = lane == 0 ? scenario : secondScenario;
                        foreach (var trial in trials.Values)
                            VerifyTrial(currentScenario, trial[lane], usedContexts);
                        Assert.DoesNotContain(baseline[lane].Requests, request => request.Route == "decision");
                        Assert.All(baseline[lane].Requests, request => Assert.Null(request.Expression));
                        foreach (var (treatment, treatmentTrials) in trials.Where(entry => entry.Key != "baseline"))
                        {
                            var candidate = treatmentTrials[lane];
                            var (applied, decisionOutcome) = VerifyTreatment(currentScenario, candidate, contract,
                                allowNoDecision: twoSlots is not null && treatment == "max1");
                            bool? omittedWavesEqual = decisionOutcome == "omitted"
                                ? baseline[lane].Played.Select(clip => clip.Sha256).SequenceEqual(candidate.Played.Select(clip => clip.Sha256))
                                : null;
                            if (applied && pair != 0) steeredMeasured++;
                            await writer.WriteLineAsync(JsonSerializer.Serialize(new
                            {
                                type = "pair",
                                pair,
                                lane,
                                treatment,
                                scenario = currentScenario.Name,
                                applied,
                                decisionOutcome,
                                omittedWavesEqual,
                                warmup = pair == 0,
                                addedEstimatedOnsetMs = candidate.Played[0].EstimatedOnsetMs - baseline[lane].Played[0].EstimatedOnsetMs
                            }, Json));
                        }
                    }
                    await writer.FlushAsync(token);
                    pair++;

                    async Task<Trial[]> RunArmAsync(string arm, VoiceExpressionSelector? armSelector)
                    {
                        // The setup helper claims the global inbox head. Isolate the two synthetic
                        // arrivals before overlapping the owner-scoped playback preparation.
                        var firstItem = await PrepareTrialAsync(voice, scenario, token);
                        if (secondVoice is null)
                            return [await RunTrialAsync(arm, pair, 0, scenario, voice, firstItem, speech, armSelector, clients,
                                report, writer, writing, null, token)];

                        var secondItem = await PrepareTrialAsync(secondVoice, secondScenario, token);
                        var barrier = new PreparationBarrier();
                        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
                        return await Task.WhenAll(RunLaneAsync(0, scenario, voice, firstItem),
                            RunLaneAsync(1, secondScenario, secondVoice, secondItem));

                        async Task<Trial> RunLaneAsync(int lane, Scenario laneScenario, VoiceFixture laneVoice, ChannelVoiceOutboxItem item)
                        {
                            try
                            {
                                return await RunTrialAsync(arm, pair, lane, laneScenario, laneVoice, item, speech, armSelector,
                                    clients, report, writer, writing, barrier, lifetime.Token);
                            }
                            catch
                            {
                                await lifetime.CancelAsync();
                                throw;
                            }
                        }
                    }
                }
                Assert.True(steeredMeasured > 0, "No measured pair exercised actual Zonos expression steering.");
            }
        }

        private static void VerifyTrial(Scenario scenario, Trial result, HashSet<string> usedContexts)
        {
            Assert.Equal("played", result.State);
            Assert.Equal(2, result.Played.Length);
            var requests = result.Requests.Where(request => request.Route == "speech").ToArray();
            Assert.Equal(new[] { scenario.First, scenario.Second }, requests.Select(request => request.Input));
            Assert.All(requests, request =>
            {
                Assert.Equal(Profile, request.Voice);
                Assert.Equal(result.Context, request.Context);
                Assert.Equal((int)HttpStatusCode.OK, request.Status);
            });
            Assert.True(usedContexts.Add(result.Context), "Each reply must have its own new context.");
        }

        private static (bool Applied, string? DecisionOutcome) VerifyTreatment(Scenario scenario, Trial candidate,
            Jev2Contract? contract, bool allowNoDecision)
        {
            var decisionRequests = candidate.Requests.Where(request => request.Route == "decision").ToArray();
            Assert.InRange(decisionRequests.Length, contract is not null && !allowNoDecision ? 1 : 0, 1);
            if (decisionRequests is [var modelRequest])
            {
                Assert.Equal(scenario.First, modelRequest.Input);
                Assert.Equal(scenario.Prompt, modelRequest.Context);
            }
            var steered = candidate.Requests.Where(request => request.Route == "speech").ToArray();
            Assert.Equal(steered[0].Expression, steered[1].Expression);
            if (contract is not null)
            {
                if (decisionRequests.Length == 0)
                {
                    Assert.Null(steered[0].Expression);
                    return (false, "no-decision-request");
                }
                var native = decisionRequests[0];
                Assert.InRange(native.HeadersAtMs, native.RequestAtMs, steered[0].RequestAtMs);
                var applied = VerifyJev2Decision(native, steered[0].Expression, contract);
                if (scenario.Jev2Applies is { } expected) Assert.Equal(expected, applied);
                return (applied, applied ? "steered" : "omitted");
            }
            if (steered[0].Expression is null) return (false, null);
            Assert.Equal((int)HttpStatusCode.OK, Assert.Single(decisionRequests).Status);
            return (true, null);
        }

        private static bool VerifyJev2Decision(RequestSample modelRequest, string? expression, Jev2Contract contract)
        {
            Assert.Equal(Jev2Model, modelRequest.Model);
            Assert.Equal((int)HttpStatusCode.OK, modelRequest.Status);
            Assert.Null(modelRequest.ErrorType);
            Assert.NotNull(modelRequest.DecisionQuestions);
            Assert.NotNull(modelRequest.DecisionBody);
            using var questions = JsonDocument.Parse(modelRequest.DecisionQuestions);
            Assert.True(JsonElement.DeepEquals(contract.Questions, questions.RootElement));
            var strict = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };
            using var response = JsonDocument.Parse(modelRequest.DecisionBody, strict);
            var answers = response.RootElement.GetProperty("answers");
            Assert.Equal(contract.Axes.Length, answers.EnumerateObject().Count());
            var expected = new Dictionary<string, double>(StringComparer.Ordinal);
            var applied = false;
            foreach (var (axis, signed) in contract.Axes)
            {
                var answer = answers.GetProperty(axis);
                Assert.Equal("score", answer.GetProperty("type").GetString());
                var score = answer.GetProperty("score").GetDouble();
                Assert.InRange(score, 0, 4);
                var ordinal = score / 4;
                var strength = contract.Calibration.Apply(axis, signed ? 2 * ordinal - 1 : ordinal, signed);
                if (strength != 0) expected.Add(axis, strength);
                if (Math.Abs(strength) > (signed ? 0.10 : 0)) applied = true;
            }
            if (!applied)
            {
                Assert.Null(expression);
                return false;
            }
            Assert.NotNull(expression);
            using var output = JsonDocument.Parse(expression, strict);
            Assert.Equal(expected.Count, output.RootElement.EnumerateObject().Count());
            foreach (var (axis, strength) in expected)
                Assert.Equal(strength, output.RootElement.GetProperty(axis).GetDouble());
            return true;
        }

        private static Uri ReadZonosUrl(string? configured, bool jev2)
        {
            if (jev2 && configured is "http://192.168.1.50:8007" or "http://192.168.1.50:8007/")
                return ZonosUrl;
            if (!jev2 && configured is null) return ZonosUrl;
            return ReadLoopbackUrl(configured, "/", "HARNESS_TEST_ZONOS_EXPRESSION_ZONOS_URL");
        }

        private static string ReadJev2DecisionUrl(string configured) =>
            ReadLoopbackUrl(configured, "/v1/systemone", "HARNESS_TEST_ZONOS_EXPRESSION_ENDPOINT").AbsoluteUri;

        private static Uri ReadLoopbackUrl(string? configured, string path, string setting)
        {
            if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || !uri.IsLoopback
                || (uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) && uri.Host != "localhost")
                || uri.AbsolutePath != path || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException($"{setting} must specify an HTTP(S) loopback URL with path {path}.", nameof(configured));
            return uri;
        }

        private static async Task<byte[]> ReadDecisionResourceAsync(string name, CancellationToken token)
        {
            await using var resource = typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream(name);
            Assert.NotNull(resource);
            Assert.InRange(resource.Length, 1, 16_384);
            var bytes = new byte[(int)resource.Length];
            await resource.ReadExactlyAsync(bytes, token);
            return bytes;
        }

        private static async Task<Jev2Contract> LoadJev2ContractAsync(CancellationToken token)
        {
            var questions = await ReadDecisionResourceAsync("VoiceExpressionJev2Questions.json", token);
            var calibration = await ReadDecisionResourceAsync("VoiceExpressionJev2Calibration.json", token);
            var questionsHash = Convert.ToHexStringLower(SHA256.HashData(questions));
            var calibrationHash = Convert.ToHexStringLower(SHA256.HashData(calibration));
            Assert.Equal("fc0fcdd3d65f11eba608e19a1c56e46609a039b60b5fb8bdeed9e26a0c2b76d8", questionsHash);
            Assert.Equal("cd3a63b6a54146f0e571df9e207b0b8090beefcfefa7caa2c14463d8fce3447e", calibrationHash);
            using var document = JsonDocument.Parse(questions);
            var axes = document.RootElement.EnumerateObject().Select(question => (question.Name,
                Signed: question.Name is "valence" or "arousal" or "projection" or "pace" or "chatty" or "lively" or "hesitant")).ToArray();
            Assert.Equal(13, axes.Length);
            using var stream = new MemoryStream(calibration, writable: false);
            using var settings = new ConfigurationManager();
            settings.AddJsonStream(stream);
            Assert.Equal(questionsHash, settings["questionsSha256"]);
            return new(document.RootElement.Clone(), axes, new(settings, axes), questionsHash, calibrationHash);
        }

        private static async Task<ChannelVoiceOutboxItem> PrepareTrialAsync(VoiceFixture voice, Scenario scenario,
            CancellationToken token)
        {
            var reply = $"{scenario.First} {scenario.Second}";
            Assert.Equal(new[] { scenario.First, scenario.Second }, ChannelVoiceOutboxWorker.Pieces(reply));
            var eventId = await voice.SayAsync($"zonos-{Guid.NewGuid():N}", "allowed", "James", scenario.Prompt);
            var run = await voice.RunOfAsync(eventId);
            await voice.StartAsync(run);
            await voice.CompleteAsync(run, reply);
            await voice.Outbox.ProjectTerminalRunsAsync(token, [voice.Owner]);
            var item = Require(await voice.Outbox.ClaimAsync(token, [voice.Owner]));
            Assert.Equal(run, item.SourceRunId);
            Assert.Equal(voice.Owner, item.OwnerUserId);
            return item;
        }

        private static async Task<Trial> RunTrialAsync(string arm, int pair, int lane, Scenario scenario, VoiceFixture voice,
            ChannelVoiceOutboxItem item, ProviderSpeechService speech, VoiceExpressionSelector? selector, MeasuringClients clients,
            string report, StreamWriter writer, SemaphoreSlim writing, PreparationBarrier? barrier, CancellationToken token)
        {
            var root = Directory.CreateTempSubdirectory("harness-zonos-http-");
            try
            {
                var settings = new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Channels:Cloak:MediaRootPath"] = root.FullName }).Build());
                var activity = voice.Services.GetRequiredService<ChannelVoiceActivityLog>();
                var sample = clients.Begin(barrier);
                var player = new MeasuringPlayer(new CloakSpoolOwnership(settings), item.Target, sample, report, $"{pair:D2}-{arm}-{lane}");
                using var worker = new ChannelVoiceOutboxWorker(voice.Outbox, new(), player, speech, settings,
                    new(), NullLogger<ChannelVoiceOutboxWorker>.Instance, activity, expressions: selector)
                { QuietAgainAfter = TimeSpan.FromHours(1) };
                Trial trial;
                try
                {
                    await worker.DeliverAsync(item, token);
                }
                finally
                {
                    var done = sample.Elapsed();
                    var receipt = await ScalarAsync<string>(voice.Cs, """
                        SELECT COALESCE(max(detail::text),'{}') FROM channel_voice_activity
                        WHERE outbox_id=@id AND kind='agent_speech'
                        """, item.Id);
                    var state = await ScalarAsync<string>(voice.Cs,
                        "SELECT status FROM channel_voice_outbox WHERE id=@id", item.Id);
                    using var detail = JsonDocument.Parse(receipt);
                    trial = new("trial", pair, lane, scenario.Name, arm, item.Id.ToString("N"), state, done,
                        detail.RootElement.Clone(), [.. sample.Requests], [.. player.Played], player.Failure);
                    await writing.WaitAsync(CancellationToken.None);
                    try
                    {
                        await writer.WriteLineAsync(JsonSerializer.Serialize(trial, Json));
                        await writer.FlushAsync(CancellationToken.None);
                    }
                    finally { writing.Release(); }
                }
                return trial;
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }

        private static double MillisecondsSince(long origin) => Stopwatch.GetElapsedTime(origin).TotalMilliseconds;

        private static async Task<(string? Hash, string? ExpectedQuestionsHash)> ApplyCalibrationAsync(
            Dictionary<string, string?> settings, CancellationToken token)
        {
            var path = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_CALIBRATION_JSON");
            if (string.IsNullOrWhiteSpace(path)) return (null, null);
            await using var input = File.OpenRead(path);
            Assert.InRange(input.Length, 1, 16_384);
            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes, token);
            using var calibration = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            var root = calibration.RootElement;
            const string prefix = "Channels:VoiceExpression:Calibration:";
            foreach (var key in new[] { "Gain", "BiasMix", "Deadzone" })
            {
                var jsonName = $"{char.ToLowerInvariant(key[0])}{key[1..]}";
                var value = root.GetProperty(jsonName);
                Assert.Equal(JsonValueKind.Number, value.ValueKind);
                settings.Add(prefix + key, value.GetRawText());
            }
            foreach (var property in root.GetProperty("neutral").EnumerateObject())
            {
                Assert.Equal(JsonValueKind.Number, property.Value.ValueKind);
                settings.Add(prefix + "Neutral:" + property.Name, property.Value.GetRawText());
            }
            var questionsHash = root.TryGetProperty("questionsSha256", out var hash) ? hash.GetString() : null;
            return (Convert.ToHexStringLower(SHA256.HashData(bytes)), questionsHash);
        }

        private sealed record Scenario(string Name, string Prompt, string First, string Second, bool? Jev2Applies = null);
        private sealed record Jev2Contract(JsonElement Questions, (string Name, bool Signed)[] Axes,
            VoiceExpressionCalibration Calibration, string QuestionsHash, string CalibrationHash);
        private sealed record Trial(string Type, int Pair, int Lane, string Scenario, string Arm, string Context, string State,
            double DeliveryMs, JsonElement Activity, RequestSample[] Requests, PlayedSample[] Played, string? Failure);
        private sealed record RequestSample(string Route, string? Input, string? Context, string? Voice, string? Expression,
            double RequestAtMs, double HeadersAtMs, int? Status, string? ErrorType, string? Model = null,
            [property: JsonIgnore] string? DecisionQuestions = null, [property: JsonIgnore] byte[]? DecisionBody = null);
        private sealed record PlayedSample(string File, string Sha256, double HandoffMs, double OffsetMs,
            double EstimatedOnsetMs, double DurationMs);
        private sealed record HttpTrial(long Start, PreparationBarrier? Barrier, ConcurrentQueue<RequestSample> Requests)
        {
            internal double Elapsed()
            {
                var release = Barrier?.ReleasedAt ?? 0;
                return MillisecondsSince(release > 0 ? release : Start);
            }
        }

        // Align only the first spool per delivery so the two real selection/synthesis paths overlap.
        private sealed class PreparationBarrier
        {
            private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _arrived;
            private long _releasedAt;
            internal long ReleasedAt => Volatile.Read(ref _releasedAt);

            internal Task WaitAsync(CancellationToken token)
            {
                if (Interlocked.Increment(ref _arrived) == 2)
                {
                    Volatile.Write(ref _releasedAt, Stopwatch.GetTimestamp());
                    _ready.SetResult();
                }
                return _ready.Task.WaitAsync(token);
            }
        }

        private sealed class MeasuringClients(bool captureDecisions) : IHttpClientFactory, IDisposable
        {
            private readonly ProbeHandler _handler = new(captureDecisions);

            internal HttpTrial Begin(PreparationBarrier? barrier)
            {
                var trial = new HttpTrial(Stopwatch.GetTimestamp(), barrier, new());
                _handler.Trial.Value = trial;
                return trial;
            }

            public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            public void Dispose() => _handler.Dispose();
        }

        private sealed class ProbeHandler(bool captureDecisions) : DelegatingHandler(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false
        })
        {
            internal AsyncLocal<HttpTrial?> Trial { get; } = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var trial = Trial.Value ?? throw new InvalidOperationException("No benchmark trial owns the HTTP request.");
                var start = trial.Elapsed();
                var speech = request.RequestUri!.AbsolutePath == "/v1/audio/speech";
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                string? Read(JsonElement element, string key) => element.TryGetProperty(key, out var value) ? value.GetString() : null;
                var json = body.RootElement;
                var state = speech ? json : json.GetProperty("state");
                var input = Read(state, speech ? "input" : "speech");
                var context = Read(state, speech ? "context_id" : "message_being_answered");
                var voice = Read(json, "voice");
                var expression = json.TryGetProperty("expression", out var supplied) ? supplied.GetRawText() : null;
                HttpResponseMessage? response = null;
                try
                {
                    response = await base.SendAsync(request, token);
                    var headers = trial.Elapsed();
                    byte[]? decisionBody = null;
                    string? decisionQuestions = null;
                    string? model = null;
                    if (captureDecisions && !speech && response.IsSuccessStatusCode &&
                        response.Content.Headers.ContentLength is not > MaximumDecisionBytes)
                    {
                        // Buffer once on the wire so the selector can consume the same body. The offline
                        // verifier uses an extra bounded copy, which is included in the measured path.
                        await response.Content.LoadIntoBufferAsync(MaximumDecisionBytes, token);
                        decisionBody = await response.Content.ReadAsByteArrayAsync(token);
                        decisionQuestions = json.GetProperty("questions").GetRawText();
                        model = Read(json, "model");
                    }
                    trial.Requests.Enqueue(new(speech ? "speech" : "decision", input, context, voice, expression, start,
                        headers, (int)response.StatusCode, null, model, decisionQuestions, decisionBody));
                    return response;
                }
                catch (Exception ex)
                {
                    response?.Dispose();
                    trial.Requests.Enqueue(new(speech ? "speech" : "decision", input, context, voice, expression, start,
                        trial.Elapsed(), null, ex.GetType().Name));
                    throw;
                }
            }
        }

        private sealed class MeasuringPlayer(CloakSpoolOwnership spools, ChannelVoiceTarget target, HttpTrial sample,
            string report, string name) : IChannelVoicePlayer
        {
            private readonly ChannelVoiceSession _session = new("connected", target.ScopeId, target.ConversationId,
                MediaReady: true, MediaState: "ready", CanListen: true, CanSpeak: true);
            private bool _firstPreparation = true;
            internal List<PlayedSample> Played { get; } = [];
            internal string? Failure { get; private set; }

            public Task<CloakSpoolOwnership.Lease?> ReserveOwnedAudioAsync(Guid accountId, string audioPath, CancellationToken token) =>
                Task.FromResult<CloakSpoolOwnership.Lease?>(spools.Reserve(accountId, audioPath, ".audio", "N"));

            public async Task<ChannelVoiceSession> ReadPlaybackSessionAsync(Guid accountId, CancellationToken token)
            {
                if (_firstPreparation)
                {
                    _firstPreparation = false;
                    if (sample.Barrier is { } barrier) await barrier.WaitAsync(token);
                }
                return _session;
            }

            public async Task<ChannelVoicePlayback> PlayOwnedAudioAsync(Guid accountId, ChannelVoiceTarget playbackTarget,
                CloakSpoolOwnership.Lease spool, CancellationToken token, bool awaitQuiet = false, bool continues = false)
            {
                var handoff = sample.Elapsed();
                try
                {
                    var wave = await File.ReadAllBytesAsync(spool.Path, token);
                    var (offset, duration) = MeasureWave(wave);
                    var file = $"{name}-{Played.Count}.wav";
                    await using var destination = new FileStream(Path.Combine(report, file), FileMode.CreateNew, FileAccess.Write);
                    await destination.WriteAsync(wave, token);
                    Played.Add(new(file, Convert.ToHexStringLower(SHA256.HashData(wave)), handoff, offset, handoff + offset, duration));
                    return new(_session, null);
                }
                finally { spool.Finish(); }
            }

            public Task ReportVoiceSpeechAsync(Guid accountId, string? failure)
            {
                Failure = failure;
                return Task.CompletedTask;
            }
        }

        private static (double OnsetMs, double DurationMs) MeasureWave(byte[] bytes)
        {
            Assert.InRange(bytes.Length, 44, ProviderSpeechContract.MaxAudioBytes);
            Assert.True(bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8));
            var rate = 0;
            ReadOnlySpan<byte> data = default;
            for (var offset = 12; offset <= bytes.Length - 8;)
            {
                var tag = bytes.AsSpan(offset, 4);
                var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
                var from = offset + 8;
                if (tag.SequenceEqual("data"u8))
                {
                    data = bytes.AsSpan(from, (int)Math.Min((long)size, bytes.Length - from));
                    break;
                }
                Assert.True(size <= bytes.Length - from);
                if (tag.SequenceEqual("fmt "u8))
                {
                    Assert.True(size >= 16);
                    Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(from)));
                    Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(from + 2)));
                    rate = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(from + 4));
                    Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(from + 14)));
                }
                offset = from + (int)size + ((int)size & 1);
            }
            Assert.Equal(44_100, rate);
            var window = rate / 50;
            var count = data.Length / 2;
            var consecutive = 0;
            for (var offset = 0; offset + window <= count; offset += window)
            {
                var squares = 0d;
                for (var sample = offset; sample < offset + window; sample++)
                {
                    var amplitude = BinaryPrimitives.ReadInt16LittleEndian(data[(sample * 2)..]) / 32768d;
                    squares += amplitude * amplitude;
                }
                consecutive = squares / window >= 0.0001 ? consecutive + 1 : 0;
                if (consecutive == 2) return ((offset - window) * 1000d / rate, count * 1000d / rate);
            }
            throw new InvalidDataException("The rendered WAV has no sustained audible window.");
        }
    }
}
