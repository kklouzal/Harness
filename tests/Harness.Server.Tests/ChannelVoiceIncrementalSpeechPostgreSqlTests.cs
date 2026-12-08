using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Incremental speech (docs/channels.md#incremental-speech): a voice reply is spoken piece by piece while its run
// streams, through the one delivery row of that run.
public sealed partial class ChannelTransportPostgreSqlTests
{
    // A voice turn whose run is "running", its stream, and a delivery worker that follows it.
    private sealed class LiveVoice(VoiceFixture voice, string root, Func<string, Task>? onPlay = null, string? failSynthesisOf = null,
        bool live = true, string? providerType = null, bool? zonosExpression = null, IHttpClientFactory? decisionClients = null,
        bool zonosOutputGain = false) : IDisposable
    {
        internal const string QuietInput = "Nova, please say this quietly and tell me about Everest.";
        internal AssistantDeltaBroadcaster Stream { get; } = new();
        internal ChannelVoiceLiveReplies? Replies { get; private set; }
        internal ChannelVoiceOutboxWorker Worker { get; private set; } = null!;
        internal RecordingVoicePlayer Player { get; private set; } = null!;
        internal SpeechTextProvider Tts { get; } = new(zonosExpression.HasValue || zonosOutputGain ? ProviderTypes.OpenAiTextToSpeech : null)
        { FailOn = failSynthesisOf };
        internal ChannelVoicePlaybackStops Stops { get; } = new((_, _) => Task.CompletedTask);
        internal Guid Run { get; private set; }
        internal VoiceFixture Voice => voice;
        private CloakAdapterSettings _settings = null!;

        // A delivery worker of a process that does not hold the run's stream (after a restart).
        internal ChannelVoiceOutboxWorker WorkerWithoutStream() => new(voice.Outbox, new ChannelVoiceOutboxWakeSignal(), Player,
            new ProviderSpeechService(new SpeechRegistry(new ProviderConfig(Guid.NewGuid(), null, "Speech", Tts.Descriptor.Type, null,
                "voice", TimeSpan.FromSeconds(10), true, 0)), new ProviderAdapterCatalog([Tts])), _settings,
            new DatabaseInitializationReadiness(), NullLogger<ChannelVoiceOutboxWorker>.Instance)
        { QuietAgainAfter = TimeSpan.FromHours(1) };

        internal void ToolCall(string providerCallId) =>
            Stream.AcknowledgeToolCallStarted(voice.Owner, voice.Conversation.Id, Run, providerCallId);

        internal async Task<LiveVoice> StartAsync()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Channels:Cloak:MediaRootPath"] = root,
                ["ConnectionStrings:Postgres"] = voice.Cs,
                ["Channels:VoiceExpression:Endpoint"] = "http://127.0.0.1:9000/v1/decision",
                ["Channels:VoiceExpression:Model"] = zonosOutputGain ? null : "test-decision-model",
                ["Channels:VoiceExpression:Variant"] = zonosOutputGain ? "jev2" : null,
            }).Build();
            var settings = _settings = new CloakAdapterSettings(configuration);
            Player = new(new CloakSpoolOwnership(settings), onPlay ?? (_ => Task.CompletedTask)) { OnlyFirstWaitsForQuiet = false };
            if (live) Replies = new(new ChannelVoiceOutboxWakeSignal(), Stream);
            var speechProvider = new ProviderConfig(Guid.NewGuid(), null, "Speech", Tts.Descriptor.Type, null, "voice",
                TimeSpan.FromSeconds(10), true, 0,
                ConfigurationJson: zonosOutputGain || zonosExpression.HasValue
                    ? JsonSerializer.Serialize(new { zonosExpression, zonosOutputGain }) : "{}");
            Worker = new(voice.Outbox, new ChannelVoiceOutboxWakeSignal(), Player,
                new ProviderSpeechService(new SpeechRegistry(speechProvider), new ProviderAdapterCatalog([Tts])), settings,
                new DatabaseInitializationReadiness(), NullLogger<ChannelVoiceOutboxWorker>.Instance,
                voice.Services.GetRequiredService<ChannelVoiceActivityLog>(), Stops, Replies,
                voice.Services.GetRequiredService<ProviderPluginDescriptorCatalog>(),
                expressions: decisionClients is null ? null : new VoiceExpressionSelector(configuration, decisionClients, voice.Outbox))
            { QuietAgainAfter = TimeSpan.FromHours(1) };
            var input = zonosOutputGain ? QuietInput : "Nova, tell me about Everest.";
            Run = await voice.RunOfAsync(await voice.SayAsync($"live-{Guid.NewGuid():N}", "allowed", "james", input));
            await voice.StartAsync(Run, providerType);
            Assert.True(Stream.Start(voice.Owner, voice.Conversation.Id, Run));
            return this;
        }

        internal void Write(string text) => Stream.Publish(voice.Owner, voice.Conversation.Id, Run, text);
        internal void EndTurn(bool kept) => Stream.ResetProviderTurn(voice.Owner, voice.Conversation.Id, Run, kept);
        internal void EndStream() => Stream.Complete(voice.Owner, voice.Conversation.Id, Run);

        // The row of the streaming run, claimed as the worker claims it, and its delivery under way.
        internal async Task<(ChannelVoiceOutboxItem Item, Task Delivery)> DeliverAsync()
        {
            await Worker.BeginLiveRepliesAsync(CancellationToken.None);
            var item = Require(await voice.Outbox.ClaimAsync(CancellationToken.None, liveRuns: Replies!.BegunRuns()));
            Assert.Equal(Run, item.SourceRunId);
            return (item, Task.Run(() => Worker.DeliverAsync(item, CancellationToken.None)));
        }

        internal Task<string> RowAsync() => ScalarAsync<string>(voice.Cs, """
            SELECT status || '|' || (first_audio_at IS NOT NULL) || '|' || COALESCE(last_error, '') || '|' || content
            FROM channel_voice_outbox WHERE source_run_id=@id
            """, Run);

        // The run waits for its provider after an outage: still running, its stream ended (RunWorker, RunPausedException).
        internal async Task PauseAsync()
        {
            await ExecuteAsync(voice.Cs, """
                UPDATE runs SET provider_wait_since=clock_timestamp(), provider_wait_state='{}'::jsonb WHERE id=@id
                """, Run);
            EndStream();
        }

        // The agent_speech entry the delivery recorded, empty when there is none.
        internal Task<string> SpeechDetailAsync() => ScalarAsync<string>(voice.Cs, """
            SELECT COALESCE(max(v.detail::text), '') FROM channel_voice_activity v JOIN channel_voice_outbox o ON o.id=v.outbox_id
            WHERE o.source_run_id=@id AND v.kind='agent_speech'
            """, Run);

        internal Task EndRunAsync(string status) => ExecuteAsync(voice.Cs, $"""
            UPDATE runs SET status='{status}', completed_at=clock_timestamp(),
                error=CASE WHEN '{status}'='failed' THEN 'Provider failed.' END WHERE id=@id
            """, Run);

        public void Dispose()
        {
            Stream.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WithLiveVoiceAsync(string name, Func<VoiceFixture, LiveVoice, Task> body,
        Func<LiveVoice, string, Task>? onPlay = null, string? failSynthesisOf = null, bool live = true, string? providerType = null,
        bool? zonosExpression = null, IHttpClientFactory? decisionClients = null, bool zonosOutputGain = false)
    {
        await WithVoiceFixtureAsync(name, async voice =>
        {
            LiveVoice? self = null;
            using var session = new LiveVoice(voice, Directory.CreateTempSubdirectory("harness-voice-live-").FullName,
                onPlay is null ? null : played => onPlay(self!, played), failSynthesisOf, live, providerType, zonosExpression,
                decisionClients, zonosOutputGain);
            self = session;
            await session.StartAsync();
            await body(voice, session);
        });
    }

    private sealed class VoiceExpressionProbe(bool fail, string? responseModel = null) : HttpMessageHandler, IHttpClientFactory
    {
        internal List<(string? Input, string? Speech, JsonElement Questions)> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(VoiceExpressionSelector.HttpClientName, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync(cancellationToken));
            var state = payload.RootElement.GetProperty("state");
            var questions = payload.RootElement.GetProperty("questions");
            Requests.Add((state.GetProperty("message_being_answered").GetString(), state.GetProperty("speech").GetString(),
                questions.Clone()));
            if (fail) return new(HttpStatusCode.ServiceUnavailable);

            var answers = questions.EnumerateObject().ToDictionary(
                axis => axis.Name,
                axis => axis.Name == "quiet_action"
                    ? (object)new { type = "choice", choice = "lower", probabilities = new { @default = 0.2, lower = 0.8 } }
                    : VoiceExpressionSelectorTests.OrdinalScore(axis.Name switch
                    {
                        "valence" => 2.5,
                        "happy" => questions.TryGetProperty("quiet_action", out _) ? 2 : 1,
                        "sad" or "calm" or "angry" or "scared" or "confused" => 0,
                        _ => 2,
                    }));
            var model = responseModel ?? payload.RootElement.GetProperty("model").GetString();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { model, answers }) };
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            Assert.False(deadline.IsCancellationRequested, $"Timed out waiting for {what}.");
            await Task.Delay(10);
        }
    }

    // A clip generate_audio has just made: its tool row and the staged attachment, not yet published on a message.
    private static async Task InsertStagedClipAsync(VoiceFixture voice, Guid run, string name, int sequence)
    {
        await using var connection = new NpgsqlConnection(voice.Cs);
        await connection.OpenAsync();
        var bytes = System.Text.Encoding.UTF8.GetBytes("clip:" + name);
        await using var command = new NpgsqlCommand("""
            WITH tool AS (
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                    provider_turn_id, provider_tool_name, provider_arguments_json, command, status, provider_result_content, exit_code,
                    requested_at, started_at, completed_at)
                VALUES (gen_random_uuid(), @owner, @agent, @conversation, @run, @sequence, @sequence + 10, 'call-' || @sequence,
                    gen_random_uuid(), @tool, '{}', @tool, 'succeeded', '{"status":"attached"}', 0, clock_timestamp(),
                    clock_timestamp(), clock_timestamp())
                RETURNING id
            )
            INSERT INTO message_attachments (
                id, owner_user_id, agent_id, conversation_id, original_file_name, kind, media_type,
                byte_length, sha256, content, workspace_relative_path, source_tool_execution_id)
            SELECT gen_random_uuid(), @owner, @agent, @conversation, @name, 'audio', 'audio/ogg', @length, @sha, @content,
                'outbox/' || @name, tool.id FROM tool
            """, connection);
        command.Parameters.AddWithValue("owner", voice.Owner);
        command.Parameters.AddWithValue("agent", voice.Conversation.AgentId);
        command.Parameters.AddWithValue("conversation", voice.Conversation.Id);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("tool", GenerateAudioTool.Name);
        command.Parameters.AddWithValue("name", name + ".ogg");
        command.Parameters.AddWithValue("length", (long)bytes.Length);
        command.Parameters.AddWithValue("sha", System.Security.Cryptography.SHA256.HashData(bytes));
        command.Parameters.AddWithValue("content", bytes);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    // A stored reply's speech: the first sentence alone, then the rest in order (grouped by this reply's measured
    // synthesis rate, ChannelVoiceOutboxWorker.SegmentRoom), each play but the last saying more follows.
    private static void AssertSpokenAs(LiveVoice session, string rest)
    {
        const string first = ChannelVoiceIncrementalSpeechPostgreSqlCases.First;
        Assert.Equal("speech:" + first, session.Player.Played[0]);
        Assert.Equal(rest, string.Join(' ', session.Player.Played.Skip(1).Select(played => played["speech:".Length..])));
        Assert.Equal([.. Enumerable.Repeat(true, session.Player.Played.Count - 1), false], session.Player.Continues);
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceIncrementalSpeechPostgreSqlCases
    {
        internal const string First = "Mount Everest is the tallest mountain on Earth.";
        private const string Second = "It sits in the Himalayas on the border of Nepal and Tibet.";

        [PostgreSqlTheory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task VoiceDeliveryReusesOneOptionalExpressionAcrossSynthesisChunks(bool optedIn, bool decisionFails)
        {
            using var probe = new VoiceExpressionProbe(decisionFails);
            var token = TestContext.Current.CancellationToken;
            await WithLiveVoiceAsync("speech-expression", async (voice, session) =>
            {
                const string input = "Nova, tell me about Everest.";
                session.Write(First + " It sits in");
                var (item, delivery) = await session.DeliverAsync();
                try
                {
                    var context = await voice.Outbox.ReadExpressionContextAsync(item, token);
                    Assert.True(context.Current);
                    Assert.Equal(input, context.Text);
                    var otherOwner = await voice.Outbox.ReadExpressionContextAsync(item with { OwnerUserId = Guid.NewGuid() }, token);
                    Assert.False(otherOwner.Current);
                    Assert.Null(otherOwner.Text);
                    await UntilAsync(() => session.Tts.Requests.Count == 1, "synthesis of the first chunk");
                    session.Write(" the Himalayas on the border of Nepal and Tibet.");
                    await voice.CompleteAsync(session.Run, $"{First} {Second}");
                }
                finally { session.EndStream(); }
                await delivery.WaitAsync(TimeSpan.FromSeconds(30), token);

                Assert.Equal([First, Second], session.Tts.Requests);
                Assert.Equal(["speech:" + First, "speech:" + Second], session.Player.Played);
                Assert.Equal(Enumerable.Repeat<string?>(item.Id.ToString("N"), 2), session.Tts.ContextIds);
                var expected = optedIn && !decisionFails ? new ProviderZonosExpression(Valence: 0.25, Happy: 0.25) : null;
                Assert.Equal(Enumerable.Repeat(expected, 2), session.Tts.Expressions);
                if (optedIn)
                {
                    var decision = Assert.Single(probe.Requests);
                    Assert.Equal(input, decision.Input);
                    Assert.Equal(First, decision.Speech);
                }
                else Assert.Empty(probe.Requests);
                Assert.StartsWith("played|true||", await session.RowAsync(), StringComparison.Ordinal);
            }, zonosExpression: optedIn, decisionClients: probe);
        }

        [PostgreSqlTheory]
        [InlineData("jev-style-2b-decision-v4", 0.5, false)]
        [InlineData("jev-style-2b-decision-v4", 0.5, true)]
        [InlineData("different-model", null, true)]
        public async Task GainUsesOneAdmittedReplyDecisionForBothOriginalChunks(
            string model, double? expectedGain, bool enableExpression)
        {
            using var probe = new VoiceExpressionProbe(fail: false, responseModel: model);
            var token = TestContext.Current.CancellationToken;
            await WithLiveVoiceAsync("speech-output-gain", async (voice, session) =>
            {
                session.Write(First + " It sits in");
                var (item, delivery) = await session.DeliverAsync();
                try
                {
                    await UntilAsync(() => session.Tts.Requests.Count == 1, "synthesis of the first chunk");
                    session.Write(" the Himalayas on the border of Nepal and Tibet.");
                    await voice.CompleteAsync(session.Run, $"{First} {Second}");
                }
                finally { session.EndStream(); }
                await delivery.WaitAsync(TimeSpan.FromSeconds(30), token);

                var decision = Assert.Single(probe.Requests);
                Assert.Equal(LiveVoice.QuietInput, decision.Input);
                Assert.Equal(First, decision.Speech);
                using var baseStream = typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream(
                    "VoiceExpressionJev2Questions.json")!;
                using var baseQuestions = JsonDocument.Parse(baseStream);
                var actual = decision.Questions.EnumerateObject().ToArray();
                Assert.Equal([.. baseQuestions.RootElement.EnumerateObject().Select(axis => axis.Name), "quiet_action"],
                    actual.Select(question => question.Name));
                Assert.All(actual.Take(13), question => Assert.True(
                    JsonElement.DeepEquals(baseQuestions.RootElement.GetProperty(question.Name), question.Value)));
                using var gainStream = typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream(
                    "VoiceExpressionJev2QuietAction.json")!;
                using var gainQuestion = JsonDocument.Parse(gainStream);
                Assert.True(JsonElement.DeepEquals(gainQuestion.RootElement, actual[^1].Value));
                Assert.Equal([First, Second], session.Tts.Requests);
                Assert.Equal(["speech:" + First, "speech:" + Second], session.Player.Played);
                Assert.Equal(Enumerable.Repeat<string?>(item.Id.ToString("N"), 2), session.Tts.ContextIds);
                Assert.Equal(Enumerable.Repeat(expectedGain, 2), session.Tts.OutputGains);
                Assert.All(session.Tts.Expressions, expression => Assert.Equal(enableExpression && expectedGain is null, expression is not null));
                Assert.Single(session.Tts.Expressions.Distinct());
            }, zonosExpression: enableExpression, decisionClients: probe, zonosOutputGain: true);
        }

        [PostgreSqlFact]
        public Task TheFirstSentenceIsSpokenWhileTheRunStillWritesAndTheTurnCanNoLongerBeSuperseded() =>
            WithLiveVoiceAsync("first-sentence", async (voice, session) =>
            {
                // Nothing to say yet: the turn is still open to coalescing and has no row.
                session.Write("Mount Everest is the tallest ");
                await session.Worker.BeginLiveRepliesAsync(CancellationToken.None);
                Assert.Equal(0L, await ScalarAsync<long>(voice.Cs, "SELECT count(*) FROM channel_voice_outbox WHERE owner_user_id=@id", voice.Owner));
                session.Write("mountain on Earth. It sits in the Himalayas");

                var (item, delivery) = await session.DeliverAsync();
                // The guard: the first sentence is synthesized, but waits until the second is too.
                await UntilAsync(() => session.Tts.Requests.Count == 1, "the first sentence's synthesis");
                await Task.Delay(200);
                Assert.Empty(session.Player.Played);
                session.Write(" on the border of Nepal and Tibet. Would you like");
                await UntilAsync(() => session.Player.Played.Count >= 1, "the first sentence");
                // First audio while the run is still running and its reply unfinished.
                Assert.Equal("running", await voice.RunStateAsync(session.Run));
                Assert.Equal($"playing|true||{First}", await session.RowAsync());
                Assert.Equal("speech:" + First, session.Player.Played[0]);

                // What was said is not taken back: a new utterance no longer supersedes the turn, it waits for the next one.
                var waiting = await voice.SayAsync("second", "ann", null, "and K2?");
                Assert.Equal("running", await voice.RunStateAsync(session.Run));
                Assert.Equal(0L, await voice.SupersedesAsync());
                Assert.StartsWith("received:", await voice.EventAsync(waiting), StringComparison.Ordinal);
                // The terminal projection adds no second row, and no other process may claim this one while the run runs.
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.Null(await voice.Outbox.ClaimAsync(CancellationToken.None));

                await UntilAsync(() => session.Player.Played.Count == 2, "the second sentence");
                session.Write(" to hear more?");
                await voice.CompleteAsync(session.Run, $"{First} {Second} Would you like to hear more?");
                session.EndStream();
                await delivery;

                Assert.Equal(["speech:" + First, "speech:" + Second, "speech:Would you like to hear more?"], session.Player.Played);
                Assert.Equal([true, false, false], session.Player.Quiet);
                Assert.Equal([true, true, false], session.Player.Continues);
                // Every chunk of the one reply names the same speech context: the reply's delivery.
                Assert.Equal(Enumerable.Repeat<string?>(item.Id.ToString("N"), 3), session.Tts.ContextIds);
                // One row, played, holding the reply as it was spoken; the stream is released.
                Assert.Equal($"played|true||{First} {Second} Would you like to hear more?", await session.RowAsync());
                Assert.Equal(1L, await ScalarAsync<long>(voice.Cs, "SELECT count(*) FROM channel_voice_outbox WHERE owner_user_id=@id", voice.Owner));
                Assert.Empty(session.Replies!.BegunRuns());
                Assert.Equal([null], session.Player.SpeechReports);
            });

        [PostgreSqlFact]
        public Task TextBeforeAToolCallIsSpokenAndAClipPlaysWhenItsCallHasFinished() =>
            WithLiveVoiceAsync("tool-gap", async (voice, session) =>
            {
                session.Write("Let me set the scene for you.");
                session.ToolCall("call-1");
                session.EndTurn(kept: true);
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Player.Played.Count == 1, "the text before the call");
                // The tool finishes: its clip plays at once, before the run writes anything more.
                await InsertStagedClipAsync(voice, session.Run, "lute", 1);
                session.Stream.NotifyDurableStateChanged(voice.Owner, voice.Conversation.Id);
                await UntilAsync(() => session.Player.Played.Count == 2, "the clip");
                Assert.Equal("running", await voice.RunStateAsync(session.Run));
                session.Write("The bard lifts her lute and plays. ");
                // A second call whose clip is ready before the delivery reaches the text written before it: that text
                // still comes first, then the clip, then what the run wrote after the call.
                session.ToolCall("call-2");
                session.EndTurn(kept: true);
                await InsertStagedClipAsync(voice, session.Run, "cheer", 2);
                session.Write("The room falls silent.");
                await voice.CompleteAsync(session.Run, "The room falls silent.");
                session.EndStream();
                await delivery;
                Assert.Equal(["speech:Let me set the scene for you.", "clip:lute", "speech:The bard lifts her lute and plays.",
                    "clip:cheer", "speech:The room falls silent."], session.Player.Played);
                Assert.StartsWith("played|true||", await session.RowAsync(), StringComparison.Ordinal);
            });

        [PostgreSqlFact]
        public Task AToolCallBeforeTheReplysFirstWordsDoesNotLiftTheGuard() =>
            WithLiveVoiceAsync("tool-first", async (voice, session) =>
            {
                // The run searches before it writes anything: the silence after its first sentence would be the reply's
                // own, so the first sentence still waits until the second is synthesized.
                session.ToolCall("call-1");
                session.EndTurn(kept: true);
                session.Write($"{First} It sits in the Hima");
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Tts.Requests.Count == 1, "the first sentence's synthesis");
                await Task.Delay(200);
                Assert.Empty(session.Player.Played);
                session.Write("layas on the border of Nepal and Tibet.");
                await voice.CompleteAsync(session.Run, $"{First} {Second}");
                session.EndStream();
                await delivery;
                Assert.Equal(["speech:" + First, "speech:" + Second], session.Player.Played);
            });

        [PostgreSqlFact]
        public Task TheStopWordCutsARunningReplyAndWhatTheRunWritesAfterwardsIsNotSpoken() =>
            WithLiveVoiceAsync("stop", async (voice, session) =>
            {
                session.Write($"{First} {Second} And");
                var (_, delivery) = await session.DeliverAsync();
                await delivery;
                Assert.Equal(["speech:" + First], session.Player.Played);
                // The run goes on and finishes; its text is in the transcript, and nothing more of it is spoken.
                session.Write(" there is much more to tell you about it.");
                await session.Worker.BeginLiveRepliesAsync(CancellationToken.None);
                await voice.CompleteAsync(session.Run, $"{First} {Second} And there is much more to tell you about it.");
                session.EndStream();
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.Null(await voice.Outbox.ClaimAsync(CancellationToken.None));
                Assert.StartsWith($"played|true|Stopped by the voice stop word; the rest of this reply was not played.|{First}",
                    await session.RowAsync(), StringComparison.Ordinal);
                Assert.Empty(session.Replies!.BegunRuns());
            }, onPlay: async (session, played) =>
            {
                Assert.True(await session.Stops.StopAsync(session.Voice.Account.Id, CancellationToken.None));
                throw new ChannelProtocolException("Cloak voice playback was stopped by the voice stop word.");
            });

        [PostgreSqlFact]
        public Task TheStopWordWhileTheReplyWaitsForItsNextSentenceEndsIt() =>
            WithLiveVoiceAsync("stop-waiting", async (voice, session) =>
            {
                session.Write($"{First} {Second} And");
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Player.Played.Count == 2, "the first two sentences");
                // The delivery waits for the run to finish its next sentence; the stop word ends it there.
                Assert.True(await session.Stops.StopAsync(voice.Account.Id, CancellationToken.None));
                await delivery;
                session.Write(" there is much more to tell you about it.");
                Assert.Equal(["speech:" + First, "speech:" + Second], session.Player.Played);
                Assert.StartsWith("played|true|Stopped by the voice stop word; the rest of this reply was not played.|",
                    await session.RowAsync(), StringComparison.Ordinal);
                using var detail = JsonDocument.Parse(await session.SpeechDetailAsync());
                Assert.Equal("stopped", detail.RootElement.GetProperty("outcome").GetString());
            });

        [PostgreSqlFact]
        public Task ASpeechFailureOnALaterPieceKeepsWhatWasSpokenAndRecordsTheRestAsNotSpoken() =>
            WithLiveVoiceAsync("tts-later", async (voice, session) =>
            {
                session.Write($"{First} {Second} And");
                var (_, delivery) = await session.DeliverAsync();
                await delivery;
                Assert.Equal(["speech:" + First], session.Player.Played);
                Assert.Equal(["Speech provider is down."], session.Player.SpeechReports);
                var authored = $"{First} {Second} And there is more.";
                await voice.CompleteAsync(session.Run, authored);
                session.EndStream();
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                Assert.Null(await voice.Outbox.ClaimAsync(CancellationToken.None));
                Assert.Equal(authored, await ScalarAsync<string>(voice.Cs,
                    "SELECT content FROM messages WHERE run_id=@id AND role='assistant'", session.Run));
                Assert.Equal("played|true|Text-to-speech failed after 1 segment(s) of this reply were played; the rest was not spoken: "
                    + $"Speech provider is down.|{First}", await session.RowAsync());
            }, failSynthesisOf: Second);

        [PostgreSqlFact]
        public Task AFailedRunSaysItsNoticeLastAndACancelledRunSaysNothingMore() =>
            WithLiveVoiceAsync("ends", async (voice, session) =>
            {
                session.Write($"{First} The second highest");
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Tts.Requests.Count == 1, "the first sentence's synthesis");
                await session.EndRunAsync("failed");
                session.EndStream();
                await delivery;
                // The sentence the failure cut off is not spoken.
                Assert.Equal(["speech:" + First, "speech:" + ChannelVoiceOutboxStore.FailureNotice], session.Player.Played);
                Assert.Equal($"played|true||{First} {ChannelVoiceOutboxStore.FailureNotice}", await session.RowAsync());

                // The next turn is cancelled (Stop) after its first sentence.
                using var next = await new LiveVoice(voice, Directory.CreateTempSubdirectory("harness-voice-live-").FullName).StartAsync();
                next.Write($"{First} {Second} And");
                var (_, cancelled) = await next.DeliverAsync();
                await UntilAsync(() => next.Player.Played.Count >= 1, "the first sentence of the cancelled turn");
                await next.EndRunAsync("cancelled");
                next.EndStream();
                await cancelled;
                // What was already on its way is spoken; the unfinished sentence is not, and the row says why.
                Assert.DoesNotContain("speech:And", next.Player.Played);
                Assert.StartsWith("played|true|The run was cancelled; the rest of its reply was not spoken.|", await next.RowAsync(),
                    StringComparison.Ordinal);
            });

        [PostgreSqlFact]
        public Task ARegeneratedTurnIsNotSpokenTwice() =>
            WithLiveVoiceAsync("regenerated", async (voice, session) =>
            {
                session.Write($"{First} It sits in the Hima");
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Tts.Requests.Count == 1, "the first sentence's synthesis");
                // The provider call is repeated (a refused continuation, a resumed run): the same start, then the rest.
                session.EndTurn(kept: false);
                session.Write($"{First} It sits in the Himalayas");
                session.Write(" on the border of Nepal and Tibet.");
                await voice.CompleteAsync(session.Run, $"{First} {Second}");
                session.EndStream();
                await delivery;
                Assert.Equal(["speech:" + First, "speech:" + Second], session.Player.Played);
            });

        [PostgreSqlFact]
        public Task AfterARestartABegunDeliveryWaitsForItsRunAndIsSpokenFromTheStoredReply() =>
            WithLiveVoiceAsync("restart", async (voice, session) =>
            {
                session.Write($"{First} It sits");
                await session.Worker.BeginLiveRepliesAsync(CancellationToken.None);
                Assert.Equal($"queued|false||{First}", await session.RowAsync());
                // Another process (no stream): the row is not claimable while its run runs.
                Assert.Null(await voice.Outbox.ClaimAsync(CancellationToken.None));
                await voice.CompleteAsync(session.Run, $"{First} {Second} Would you like to hear more?");
                var item = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                await session.WorkerWithoutStream().DeliverAsync(item, CancellationToken.None);
                // The stored reply through the same pipeline: its first sentence alone, then the rest.
                AssertSpokenAs(session, $"{Second} Would you like to hear more?");
                Assert.StartsWith("played|true||", await session.RowAsync(), StringComparison.Ordinal);
            });

        [PostgreSqlFact]
        public Task EachAccountPlaysOneReplyAtATimeAndASegmentAfterAPauseWaitsForQuietAgain() =>
            WithLiveVoiceAsync("busy-quiet", async (voice, session) =>
            {
                session.Worker.QuietAgainAfter = TimeSpan.FromMilliseconds(100);
                session.Write($"{First} {Second} And");
                await session.Worker.BeginLiveRepliesAsync(CancellationToken.None);
                // An account with a delivery in progress is not claimed from.
                Assert.Null(await voice.Outbox.ClaimAsync(CancellationToken.None, busyAccounts: [voice.Account.Id],
                    liveRuns: session.Replies!.BegunRuns()));
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Player.Played.Count == 2, "the first two sentences");
                // The run pauses (a tool call) longer than the limit before it writes on.
                await Task.Delay(400);
                session.Write(" there is much more to tell you about it.");
                await voice.CompleteAsync(session.Run, $"{First} {Second} And there is much more to tell you about it.");
                session.EndStream();
                await delivery;
                Assert.Equal(["speech:" + First, "speech:" + Second, "speech:And there is much more to tell you about it."],
                    session.Player.Played);
                Assert.Equal([true, false, true], session.Player.Quiet);
            });

        [PostgreSqlFact]
        public Task EachReplyRecordsItsPartsAndTheSilenceBetweenThemAsTheBridgeTimedIt()
        {
            string? heardWhileThirdPlayed = null;
            return WithLiveVoiceAsync("pauses", async (voice, session) =>
            {
                // Three parts; the bridge reports 0.1 s, then 0.45 s, of silence before the second and the third.
                var start = new DateTime(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
                (double Start, double End)[] times = [(0, 3), (3.1, 6), (6.45, 8)];
                session.Player.Timing = index => new(start.AddSeconds(times[index].Start), start.AddSeconds(times[index].End), 0, "quiet");
                session.Write($"{First} {Second} And");
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Player.Played.Count == 2, "the first two sentences");
                // The run is still writing: the row says what the room heard and when its audio stopped (the bridge's time).
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    while (await HeardAsync(voice, session) != $"12:00:06|{First} {Second}")
                        await Task.Delay(10, deadline.Token);
                session.Write(" there is much more to tell you about it.");
                await voice.CompleteAsync(session.Run, $"{First} {Second} And there is much more to tell you about it.");
                session.EndStream();
                await delivery;
                Assert.Equal(3, session.Player.Played.Count);
                // The third part's audio cleared the stop before it started (onPlay), and its end replaced it.
                Assert.Equal($"|{First} {Second}", heardWhileThirdPlayed);
                Assert.Equal($"12:00:08|{First} {Second} And there is much more to tell you about it.", await HeardAsync(voice, session));
                using var detail = JsonDocument.Parse(await session.SpeechDetailAsync());
                var root = detail.RootElement;
                Assert.Equal("played", root.GetProperty("outcome").GetString());
                Assert.True(root.GetProperty("incremental").GetBoolean());
                Assert.Equal(3, root.GetProperty("chunksPlayed").GetInt32());
                Assert.Equal(450, root.GetProperty("pauseMaxMs").GetInt64());
                Assert.Equal(550, root.GetProperty("pauseTotalMs").GetInt64());
                Assert.Equal(1, root.GetProperty("audiblePauses").GetInt32());
            }, onPlay: async (session, played) =>
            {
                if (session.Player.Played.Count == 3) heardWhileThirdPlayed = await HeardAsync(session.Voice, session);
            });
        }

        private static Task<string> HeardAsync(VoiceFixture voice, LiveVoice session) => ScalarAsync<string>(voice.Cs, """
            SELECT COALESCE(to_char(audio_ended_at AT TIME ZONE 'UTC', 'HH24:MI:SS'), '') || '|' || COALESCE(heard_content, '')
            FROM channel_voice_outbox WHERE source_run_id=@id
            """, session.Run);

        [PostgreSqlFact]
        public Task ARunPausedForItsProviderGivesItsUnheardReplyBackAndDoesNotHoldTheAccount() =>
            WithLiveVoiceAsync("paused", async (voice, session) =>
            {
                session.Write($"{First} It sits");
                var (_, delivery) = await session.DeliverAsync();
                await UntilAsync(() => session.Tts.Requests.Count == 1, "the first sentence's synthesis");
                // The provider goes down before anything was heard: the delivery ends and the row is queued again,
                // unclaimable while the run waits, so the account's other replies are not held up behind it.
                await session.PauseAsync();
                await delivery;
                Assert.Empty(session.Player.Played);
                Assert.Equal($"queued|false||{First}", await session.RowAsync());
                Assert.Empty(await session.SpeechDetailAsync());
                Assert.Empty(session.Replies!.BegunRuns());
                Assert.Null(await voice.Outbox.ClaimAsync(CancellationToken.None, liveRuns: session.Replies.BegunRuns()));
                // A paused run begins no delivery either.
                Assert.False(await voice.Outbox.BeginLiveAsync(voice.Owner, session.Run, First, [voice.ProviderType],
                    CancellationToken.None));
                // The run resumes and ends: its reply is spoken whole, through the same pipeline.
                await voice.CompleteAsync(session.Run, $"{First} {Second}");
                var item = Require(await voice.Outbox.ClaimAsync(CancellationToken.None));
                await session.Worker.DeliverAsync(item, CancellationToken.None);
                Assert.Equal(["speech:" + First, "speech:" + Second], session.Player.Played);
                Assert.StartsWith("played|true||", await session.RowAsync(), StringComparison.Ordinal);

                // Paused after the reply was heard: what was played stays played, the rest is recorded as not spoken.
                using var next = await new LiveVoice(voice, Directory.CreateTempSubdirectory("harness-voice-live-").FullName).StartAsync();
                next.Write($"{First} {Second} And");
                var (_, heard) = await next.DeliverAsync();
                await UntilAsync(() => next.Player.Played.Count == 2, "the first two sentences");
                await next.PauseAsync();
                await heard;
                Assert.Equal($"played|true|The run paused while its provider is unavailable; the rest of its reply was not spoken.|{First} {Second}",
                    await next.RowAsync());
                using var detail = JsonDocument.Parse(await next.SpeechDetailAsync());
                Assert.Equal("interrupted_run_paused", detail.RootElement.GetProperty("outcome").GetString());
            });

        [PostgreSqlTheory]
        [InlineData(ProviderTypes.ClaudeCode)]
        [InlineData(ProviderTypes.Codex)]
        public Task AReplyOfAProviderThatRunsToolsItselfIsSpokenWhenItsRunHasEnded(string providerType) =>
            WithLiveVoiceAsync("inline-tools-" + providerType, async (voice, session) =>
            {
                // Its tool calls run inside the provider's own process, so its stream is not spoken while it runs.
                session.Write($"{First} {Second} And");
                await session.Worker.BeginLiveRepliesAsync(CancellationToken.None);
                Assert.Equal(0L, await ScalarAsync<long>(voice.Cs, "SELECT count(*) FROM channel_voice_outbox WHERE owner_user_id=@id", voice.Owner));
                Assert.Empty(session.Replies!.BegunRuns());
                session.Write(" there is much more to tell you about it.");
                await voice.CompleteAsync(session.Run, $"{First} {Second} And there is much more to tell you about it.");
                session.EndStream();
                await voice.Outbox.ProjectTerminalRunsAsync(CancellationToken.None);
                var item = Require(await voice.Outbox.ClaimAsync(CancellationToken.None, liveRuns: session.Replies.BegunRuns()));
                await session.Worker.DeliverAsync(item, CancellationToken.None);
                // The stored reply, through the same pipeline and guard: the first sentence alone, then the rest.
                AssertSpokenAs(session, $"{Second} And there is much more to tell you about it.");
                Assert.StartsWith("played|true||", await session.RowAsync(), StringComparison.Ordinal);
                using var detail = JsonDocument.Parse(await session.SpeechDetailAsync());
                Assert.False(detail.RootElement.GetProperty("incremental").GetBoolean());
            }, providerType: providerType);
    }
}
