using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VoiceExpressionSelectorTests
{
    private const string FirstReply = "Let's walk through it together.";
    private const string ValidValence = "\"valence\":{\"type\":\"score\",\"score\":0.5}";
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

    [Fact]
    public async Task MissingAxesOrDuplicateAnswerMapsKeepTheBaseline()
    {
        Assert.Null(await EvaluateAsync("""{"answers":{"valence":{"type":"score","score":0.5}}}"""));
        Assert.Null(await EvaluateAsync(ValidAnswers.Replace("\"answers\":{", "\"answers\":{},\"answers\":{", StringComparison.Ordinal)));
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
        var active = new List<Task<ProviderZonosExpression?>>(limit);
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
        return await CreateSelector(handler).SelectAsync(Reply(), FirstReply, token);
    }

    private static VoiceExpressionSelector CreateSelector(DecisionHandler handler, int? slots = null, int? deadline = null)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=unused;Database=unused",
            ["Channels:VoiceExpression:Endpoint"] = "http://127.0.0.1:9000/v1/decision",
            ["Channels:VoiceExpression:Model"] = "test-decision-model",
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
