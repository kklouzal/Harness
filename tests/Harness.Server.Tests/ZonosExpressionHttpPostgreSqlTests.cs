using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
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
        private static readonly Uri ZonosUrl = new("http://192.168.1.50:8007");
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private static readonly Scenario[] Scenarios =
        [
            new("warmup", "Did the little airport reopen?",
                "The little airport reopened this morning.", "The first flight arrived just before noon."),
            new("celebrate", "We finally got approval for the community garden!",
                "That's fantastic news for the community garden!", "Let's tell the volunteers who helped make it happen."),
            new("comfort", "My old dog died yesterday, and I'm really struggling.",
                "I'm sorry you lost such a good friend.", "It's okay to miss him and take today slowly."),
            new("plain", "Where should I leave the printed schedule?",
                "Please put the schedule on the front table.", "Everyone can pick up a copy when they arrive.")
        ];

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
            var model = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_MODEL");
            Assert.False(string.IsNullOrWhiteSpace(model), "Set HARNESS_TEST_ZONOS_EXPRESSION_MODEL.");
            var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_ZONOS_EXPRESSION_ENDPOINT");
            Assert.False(string.IsNullOrWhiteSpace(endpoint), "Set HARNESS_TEST_ZONOS_EXPRESSION_ENDPOINT.");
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
            using var clients = new MeasuringClients();
            var speech = new ProviderSpeechService(
                new SpeechRegistry(new(Guid.NewGuid(), null, "Synthetic Zonos", ProviderTypes.OpenAiTextToSpeech,
                    ZonosUrl, "tts-1", TimeSpan.FromSeconds(8), true, 0,
                    ConfigurationJson: JsonSerializer.Serialize(new { defaultVoice = Profile, zonosExpression = true }, Json))),
                new ProviderAdapterCatalog([new OpenAiTextToSpeechProviderAdapter(new(clients))]));
            var settings = new Dictionary<string, string?>
            {
                ["Channels:VoiceExpression:Endpoint"] = endpoint,
                ["Channels:VoiceExpression:Model"] = model,
                ["Channels:VoiceExpression:MaxConcurrentDecisions"] = "1",
            };
            var (calibrationSha256, expectedQuestionsSha256) = await ApplyCalibrationAsync(settings, token);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var concurrentConfiguration = new ConfigurationBuilder().AddInMemoryCollection(settings)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Channels:VoiceExpression:MaxConcurrentDecisions"] = "2" }).Build();
            await using var questions = typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream("VoiceExpressionQuestions.json");
            Assert.NotNull(questions);
            var questionsSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(questions, token));
            if (expectedQuestionsSha256 is not null) Assert.Equal(expectedQuestionsSha256, questionsSha256);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                type = "intent",
                version = 2,
                mode,
                independentDeliveriesPerArm = concurrent ? 2 : 1,
                decisionSlotsCompared = concurrent ? new[] { 1, 2 } : new[] { 1 },
                capturedAt = DateTimeOffset.UtcNow,
                model,
                questionsSha256,
                calibrationSha256,
                calibrationScope = calibrationSha256 is null ? "application defaults" : "explicit Channels:VoiceExpression:Calibration override",
                voice = Profile,
                profileSeed = ProfileSeed,
                seedSource = "Zonos profile default; application request has no seed override",
                onset = "First two consecutive 20 ms mono PCM16 windows at or above -40 dBFS RMS; simulated zero bridge delay",
                measuredFrom = concurrent
                    ? "both claimed deliveries reaching first spool preparation, before decision or synthesis requests"
                    : "entry to real claimed voice worker delivery, before sending any HTTP request",
                measuredCohorts = concurrent ? Scenarios.Length - 1 : passes * (Scenarios.Length - 1),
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
                var measuredScenarios = Enumerable.Range(0, twoSlots is null ? passes : 1).SelectMany(_ => Scenarios.Skip(1));
                foreach (var scenario in Scenarios.Take(1).Concat(measuredScenarios))
                {
                    var secondScenario = Scenarios[1 + pair % (Scenarios.Length - 1)];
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
                            var applied = VerifyTreatment(currentScenario, candidate);
                            if (applied && pair != 0) steeredMeasured++;
                            await writer.WriteLineAsync(JsonSerializer.Serialize(new
                            {
                                type = "pair", pair, lane, treatment, scenario = currentScenario.Name, applied, warmup = pair == 0,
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

        private static bool VerifyTreatment(Scenario scenario, Trial candidate)
        {
            var decisionRequests = candidate.Requests.Where(request => request.Route == "decision").ToArray();
            Assert.InRange(decisionRequests.Length, 0, 1);
            if (decisionRequests is [var modelRequest])
            {
                Assert.Equal(scenario.First, modelRequest.Input);
                Assert.Contains(scenario.Prompt, modelRequest.Context!);
            }
            var steered = candidate.Requests.Where(request => request.Route == "speech").ToArray();
            Assert.Equal(steered[0].Expression, steered[1].Expression);
            if (steered[0].Expression is null) return false;
            Assert.Equal((int)HttpStatusCode.OK, Assert.Single(decisionRequests).Status);
            return true;
        }

        private static async Task<ChannelVoiceOutboxItem> PrepareTrialAsync(VoiceFixture voice, Scenario scenario,
            CancellationToken token)
        {
            var reply = $"{scenario.First} {scenario.Second}";
            Assert.Equal(new[] { scenario.First, scenario.Second }, ChannelVoiceOutboxWorker.Pieces(reply));
            var eventId = await voice.SayAsync($"zonos-{Guid.NewGuid():N}", "allowed", "James", $"Nova, {scenario.Prompt}");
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

        private sealed record Scenario(string Name, string Prompt, string First, string Second);
        private sealed record Trial(string Type, int Pair, int Lane, string Scenario, string Arm, string Context, string State,
            double DeliveryMs, JsonElement Activity, RequestSample[] Requests, PlayedSample[] Played, string? Failure);
        private sealed record RequestSample(string Route, string? Input, string? Context, string? Voice, string? Expression,
            double RequestAtMs, double HeadersAtMs, int? Status, string? ErrorType);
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

        private sealed class MeasuringClients : IHttpClientFactory, IDisposable
        {
            private readonly ProbeHandler _handler = new();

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

        private sealed class ProbeHandler() : DelegatingHandler(new SocketsHttpHandler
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
                try
                {
                    var response = await base.SendAsync(request, token);
                    trial.Requests.Enqueue(new(speech ? "speech" : "decision", input, context, voice, expression, start,
                        trial.Elapsed(), (int)response.StatusCode, null));
                    return response;
                }
                catch (Exception ex)
                {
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
