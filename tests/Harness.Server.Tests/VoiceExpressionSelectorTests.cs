using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VoiceExpressionSelectorTests
{
    private const string FirstReply = "Let's walk through it together.";
    private const string ValidValence = "\"valence\":{\"type\":\"score\",\"score\":0.5}";
    private const double Jev2WeakProjectionBoundary = 1.4585236582072028;
    private const string ValidAnswers = """
        {"answers":{
          "valence":{"type":"score","score":0.5},
          "arousal":{"type":"score","score":3.5,"confidence":0.9,"legend":{"0":"very subdued","1":"slightly subdued","2":"usual energy","3":"slightly energized","4":"clearly excited"},"probabilities":{"0":0,"1":0,"2":0,"3":0.5,"4":0.5}},
          "projection":{"type":"score","score":2},
          "pace":{"type":"score","score":2.5},
          "chatty":{"type":"score","score":0},
          "lively":{"type":"score","score":3},
          "hesitant":{"type":"score","score":4},
          "happy":{"type":"score","score":0},
          "sad":{"type":"score","score":1.5},
          "calm":{"type":"score","score":0.25},
          "angry":{"type":"score","score":4},
          "scared":{"type":"score","score":2.5},
          "confused":{"type":"score","score":3.5}
        }}
        """;

    [Fact]
    public async Task AllThirteenOrdinalScoresMapToContinuousNativeStrengths()
    {
        var result = await EvaluateAsync(ValidAnswers, async (request, token) =>
        {
            Assert.Equal(new Uri("http://127.0.0.1:9000/v1/decision"), request.RequestUri);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("test-decision-model", payload.RootElement.GetProperty("model").GetString());
            var state = payload.RootElement.GetProperty("state");
            Assert.Equal("speech", Assert.Single(state.EnumerateObject()).Name);
            Assert.Equal(FirstReply, state.GetProperty("speech").GetString());
            var axes = payload.RootElement.GetProperty("questions").EnumerateObject().ToArray();
            Assert.Equal(13, axes.Length);
            Assert.All(axes, axis =>
            {
                Assert.Equal("score", axis.Value.GetProperty("type").GetString());
                Assert.Equal(5, axis.Value.GetProperty("criteria").GetArrayLength());
            });
        });

        Assert.Equal(new ProviderZonosExpression(Valence: -0.75, Arousal: 0.75, Projection: null, Pace: 0.25,
            Chatty: -1, Lively: 0.5, Hesitant: 1, Happy: null, Sad: 0.375, Calm: 0.0625, Angry: 1,
            Scared: 0.625, Confused: 0.875), result);
    }

    [Theory]
    [InlineData("""{"unexpectedAxis":{"type":"score","score":0.5}}""")]
    [InlineData("""{"valence":{"type":"select","score":0.5}}""")]
    [InlineData("""{"valence":{"type":"\uD800","score":0.5}}""")]
    [InlineData("""{"valence":{"type":"score"}}""")]
    [InlineData("""{"valence":{"type":"score","score":"0.5"}}""")]
    [InlineData("""{"valence":{"type":"score","score":null}}""")]
    [InlineData("""{"valence":{"type":"score","score":-0.01}}""")]
    [InlineData("""{"valence":{"type":"score","score":4.01}}""")]
    [InlineData("""{"valence":{"type":"score","score":1e9999}}""")]
    [InlineData("""{"valence":{"type":"score","score":0.5,"score":3.5}}""")]
    [InlineData("""{"valence":{"type":"select","type":"score","score":0.5}}""")]
    [InlineData("""{"valence":{"type":"score","score":0.5},"valence":{"type":"score","score":3.5}}""")]
    public async Task MalformedAxisResponseKeepsTheBaseline(string replacementObject)
    {
        var result = await EvaluateAsync(ValidAnswers.Replace(ValidValence, replacementObject[1..^1], StringComparison.Ordinal));

        Assert.Null(result);
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("null", false)]
    [InlineData("\"false\"", false)]
    [InlineData("false", true)]
    public async Task ExplicitStateTruncationKeepsTheVoiceBaseline(string truncated, bool applies)
    {
        var answer = ValidAnswers.Insert(1, $"\"truncated\":{truncated},");
        Assert.Equal(applies, await EvaluateAsync(answer) is not null);
    }

    [Fact]
    public async Task MissingAxesOrDuplicateAnswerMapsKeepTheBaseline()
    {
        Assert.Null(await EvaluateAsync("""{"answers":{"valence":{"type":"score","score":0.5}}}"""));
        Assert.Null(await EvaluateAsync(ValidAnswers.Replace("\"answers\":{", "\"answers\":{},\"answers\":{", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jev2WithoutSourceUsesThePinnedQuestionsAndOmitsAWeakRoutineDecision(bool allowOutputGain)
    {
        using var questionsStream = typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream(
            "VoiceExpressionJev2Questions.json")!;
        Assert.Equal("FC0FCDD3D65F11EBA608E19A1C56E46609A039B60B5FB8BDEED9E26A0C2B76D8",
            Convert.ToHexString(SHA256.HashData(questionsStream)));
        questionsStream.Position = 0;
        using var expectedQuestions = JsonDocument.Parse(questionsStream);
        using var handler = new DecisionHandler(Jev2RoutineAnswer(), async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("jev-style-2b-decision-v4", body.RootElement.GetProperty("model").GetString());
            Assert.True(JsonElement.DeepEquals(expectedQuestions.RootElement, body.RootElement.GetProperty("questions")));
        });

        var selector = CreateSelector(handler, variant: "jev2", model: null);
        var controls = VoiceSynthesisControls.Expression
            | (allowOutputGain ? VoiceSynthesisControls.OutputGain : VoiceSynthesisControls.None);
        Assert.Null(await selector.SelectAsync(Reply(), FirstReply, TestContext.Current.CancellationToken, controls));
    }

    [Theory]
    [InlineData("canonical", "test-decision-model")]
    [InlineData("jev2", null)]
    public async Task GainWithoutAdmittedContextDoesNotMakeAnUnusedDecision(string variant, string? model)
    {
        using var handler = new DecisionHandler(Jev2RoutineAnswer(),
            (_, _) => throw new InvalidOperationException("No decision request is expected."));
        var selector = CreateSelector(handler, variant: variant, model: model);
        Assert.Null(await selector.SelectAsync(Reply(), FirstReply, TestContext.Current.CancellationToken,
            VoiceSynthesisControls.OutputGain));
    }

    [Theory]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":0.29,"lower":0.71}}""", true)]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":0.3463009362507047,"lower":0.6536990637492953}}""", true)]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":0.41,"lower":0.59}}""", false)]
    [InlineData("""{"type":"choice","choice":"default","probabilities":{"default":0.3,"lower":0.7}}""", false)]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":0,"lower":0}}""", false)]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":0.1,"lower":0.9,"whisper":0}}""", false)]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":0,"lower":1e9999}}""", false)]
    [InlineData("""{"type":"choice","choice":"lower","probabilities":{"default":"0.1","lower":0.9}}""", false)]
    [InlineData("""{"type":"score","choice":"lower","probabilities":{"default":0.1,"lower":0.9}}""", false)]
    [InlineData("""{"type":"choice","choice":"\uD800","probabilities":{"default":0.1,"lower":0.9}}""", false)]
    public void QuietOutputRequiresThePinnedChoiceAndDirectionalSupport(string answer, bool expected)
    {
        using var json = JsonDocument.Parse(answer);
        Assert.Equal(expected, VoiceExpressionSelector.SelectsQuietOutput(json.RootElement));
    }

    [Fact]
    public async Task Jev2SendsOnlyTheQualifiedPrimaryAtItsOriginalStrength()
    {
        var token = TestContext.Current.CancellationToken;
        using var boundary = new DecisionHandler(Jev2RoutineAnswer(projection: Jev2WeakProjectionBoundary), null);
        using var strong = new DecisionHandler(Jev2RoutineAnswer(projection: Math.BitDecrement(Jev2WeakProjectionBoundary)), null);
        using var weakMood = new DecisionHandler(Jev2RoutineAnswer(calm: 0.30), null);
        Assert.Null(await CreateSelector(boundary, variant: "jev2", model: null).SelectAsync(Reply(), FirstReply, token));
        var signed = Assert.IsType<ProviderZonosExpression>(
            (await CreateSelector(strong, variant: "jev2", model: null).SelectAsync(Reply(), FirstReply, token))?.Expression);
        Assert.True(signed.Projection < -0.10);
        Assert.Equal(new ProviderZonosExpression(Projection: signed.Projection), signed);
        Assert.Null(await CreateSelector(weakMood, variant: "jev2", model: null).SelectAsync(Reply(), FirstReply, token));

        // Native mean on the operator's approved warning. Other independently plausible
        // moods cannot hitch a ride on the arousal decision.
        var warning = JsonNode.Parse(Jev2RoutineAnswer())!;
        warning["answers"]!["arousal"] = JsonNode.Parse("""
            {"type":"score","score":3.524769062040191,"probabilities":{
             "0":0.009786054043933892,"1":0.014523551597133933,"2":0.06394475635996387,
             "3":0.2646265542727444,"4":0.647119083726224}}
            """);
        warning["answers"]!["scared"] = JsonSerializer.SerializeToNode(OrdinalScore(2.4));
        using var probe = new DecisionHandler(warning.ToJsonString(), null);
        var chosen = Assert.IsType<ProviderZonosExpression>(
            (await CreateSelector(probe, variant: "jev2", model: null).SelectAsync(Reply(), FirstReply, token))?.Expression);
        Assert.Equal(0.3087084545944625, chosen.Arousal!.Value, 12);
        Assert.Equal(new ProviderZonosExpression(Arousal: chosen.Arousal), chosen);
    }

    [Fact]
    public async Task EqualStrengthAndSupportFollowThePinnedAxisOrder()
    {
        var answers = JsonNode.Parse(Jev2RoutineAnswer())!["answers"]!.AsObject();
        // Angry and happy saturate at the same calibrated limit; the endpoint's
        // arbitrary serialization order must not determine which reaches synthesis.
        answers["angry"] = JsonSerializer.SerializeToNode(OrdinalScore(4));
        answers["happy"] = JsonSerializer.SerializeToNode(OrdinalScore(4));
        var reversed = answers.Reverse().ToDictionary(pair => pair.Key, pair => pair.Value);
        using var handler = new DecisionHandler(JsonSerializer.Serialize(new { answers = reversed }), null);
        var result = await CreateSelector(handler, variant: "jev2", model: null)
            .SelectAsync(Reply(), FirstReply, TestContext.Current.CancellationToken);
        Assert.Equal(new ProviderZonosExpression(Happy: 0.4), result?.Expression);
    }

    [Theory]
    [InlineData("""{"0":0,"1":0,"2":0.5,"3":0,"4":0.5}""", false)]
    [InlineData("""{"0":0,"1":0,"2":0.25,"3":0.5,"4":0.25}""", true)]
    [InlineData("""{"0":0.0001,"1":0.0001,"2":0.1999,"3":0.6001,"4":0.1999}""", true)]
    [InlineData("""{"0":0,"1":0,"2":0,"3":0.5,"4":0.5}""", false)]
    [InlineData("""{"0":0,"1":0,"2":0,"3":0.9,"4":0}""", false)]
    [InlineData("""{"0":0,"1":0,"2":0,"3":1,"unexpected":0}""", false)]
    [InlineData("""null""", false)]
    public async Task Jev2NeedsValidDirectionalMajorityBeyondTheNeutralAnchor(string distribution, bool qualifies)
    {
        var json = JsonNode.Parse(Jev2RoutineAnswer())!;
        var axis = json["answers"]!["arousal"]!;
        axis["score"] = 3;
        axis["probabilities"] = JsonNode.Parse(distribution);
        using var handler = new DecisionHandler(json.ToJsonString(), null);
        var result = await CreateSelector(handler, variant: "jev2", model: null)
            .SelectAsync(Reply(), FirstReply, TestContext.Current.CancellationToken);
        Assert.Equal(qualifies, result?.Expression?.Arousal is not null);
    }

    [Fact]
    public async Task DefaultModeDoesNotOmitSmallSignedChanges()
    {
        var answer = ScoreAnswer(new Dictionary<string, double>
        {
            ["valence"] = 2.02,
            ["arousal"] = 2,
            ["projection"] = 2,
            ["pace"] = 2,
            ["chatty"] = 2,
            ["lively"] = 2,
            ["hesitant"] = 2,
            ["happy"] = 0,
            ["sad"] = 0,
            ["calm"] = 0,
            ["angry"] = 0,
            ["scared"] = 0,
            ["confused"] = 0,
        });
        using var handler = new DecisionHandler(answer, null);
        var current = Assert.IsType<ProviderZonosExpression>(
            (await CreateSelector(handler).SelectAsync(Reply(), FirstReply, TestContext.Current.CancellationToken))?.Expression);
        Assert.Equal(0.01, current.Valence!.Value, 12);
        Assert.Null(current.Calm);
    }

    [Fact]
    public void Jev2CannotBeCombinedWithAnUnmatchedNativeModel()
    {
        using var handler = new DecisionHandler(Jev2RoutineAnswer(), null);
        Assert.Throws<InvalidOperationException>(() => CreateSelector(handler, variant: "jev2", model: "kev-latest"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BusyDecisionSlotsDoNotQueueOrChangeTheActiveDecisions(int? configuredLimit)
    {
        var limit = configuredLimit ?? 1;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new DecisionHandler(ValidAnswers, async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
        });
        var selector = CreateSelector(handler, slots: configuredLimit);
        var active = new List<Task<VoiceSynthesisDecision?>>(limit);
        try
        {
            for (var index = 0; index < limit; index++)
                active.Add(selector.SelectAsync(Reply(), FirstReply, token));
            Assert.Null(await selector.SelectAsync(Reply(), FirstReply, token));
            Assert.Equal(limit, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
            // Keep the handler alive for every in-flight synthetic model request even during assertion failure.
            var results = await Task.WhenAll(active);
            Assert.All(results, result => Assert.NotNull(result));
        }

        Assert.NotNull(await selector.SelectAsync(Reply(), FirstReply, token));
        Assert.Equal(limit + 1, Volatile.Read(ref calls));

    }

    [Fact]
    public async Task DeadlineCancelsTheOptionalRequestAndMakesTheSlotAvailableAgain()
    {
        var token = TestContext.Current.CancellationToken;
        var calls = 0;
        var expired = false;
        using var handler = new DecisionHandler(ValidAnswers, async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                expired = true;
                throw;
            }
        });
        var selector = CreateSelector(handler, deadline: 200);

        Assert.Null(await selector.SelectAsync(Reply(), FirstReply, token));
        Assert.True(expired);
        Assert.NotNull(await selector.SelectAsync(Reply(), FirstReply, token));
        Assert.Equal(2, Volatile.Read(ref calls));

        using var caller = new CancellationTokenSource();
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => selector.SelectAsync(Reply(), FirstReply, caller.Token));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    private static async Task<ProviderZonosExpression?> EvaluateAsync(string answer,
        Func<HttpRequestMessage, CancellationToken, Task>? inspectRequest = null)
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new DecisionHandler(answer, inspectRequest);
        return (await CreateSelector(handler).SelectAsync(Reply(), FirstReply, token))?.Expression;
    }

    // Native ordinal scores from the synthetic plain-reading CH15 Jev2 receipt.
    private static string Jev2RoutineAnswer(double projection = 1.946140452592542, double calm = 0.2770183754416107)
    {
        var scores = new Dictionary<string, double>
        {
            ["valence"] = 2.016241294327091,
            ["arousal"] = 1.9336072831154891,
            ["projection"] = projection,
            ["pace"] = 1.907591952045467,
            ["chatty"] = 1.5099451684131093,
            ["lively"] = 1.9703901586756487,
            ["hesitant"] = 1.8821469940250861,
            ["happy"] = 0.14492120597091027,
            ["sad"] = 0.032674647714638044,
            ["calm"] = calm,
            ["angry"] = 0.03902263502744681,
            ["scared"] = 0.042244752116657264,
            ["confused"] = 0.22671463884101023,
        };
        return ScoreAnswer(scores);
    }

    private static string ScoreAnswer(Dictionary<string, double> scores) =>
        JsonSerializer.Serialize(new
        {
            answers = scores.ToDictionary(pair => pair.Key,
            pair => OrdinalScore(pair.Value))
        });

    // Synthetic probability mass on the two adjacent ordinal bins reconstructs the supplied mean.
    internal static object OrdinalScore(double score) => new
    {
        type = "score",
        score,
        probabilities = Enumerable.Range(0, 5).ToDictionary(i => i, i => Math.Max(0, 1 - Math.Abs(score - i)))
    };

    private static VoiceExpressionSelector CreateSelector(DecisionHandler handler, int? slots = null, int? deadline = null,
        string? variant = null, string? model = "test-decision-model")
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=unused;Database=unused",
            ["Channels:VoiceExpression:Endpoint"] = "http://127.0.0.1:9000/v1/decision",
            ["Channels:VoiceExpression:Variant"] = variant,
            ["Channels:VoiceExpression:Model"] = model,
            ["Channels:VoiceExpression:MaxConcurrentDecisions"] = slots?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Channels:VoiceExpression:DeadlineMilliseconds"] = deadline?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build();
        return new VoiceExpressionSelector(configuration, new DecisionClients(handler), new ChannelVoiceOutboxStore(configuration));
    }

    private static ChannelVoiceOutboxItem Reply() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
        new("server", "room"), FirstReply, BindingActive: true);

    private sealed class DecisionClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(VoiceExpressionSelector.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class DecisionHandler(string answer, Func<HttpRequestMessage, CancellationToken, Task>? inspectRequest)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (inspectRequest is not null) await inspectRequest(request, cancellationToken);
            return new(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
