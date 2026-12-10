using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OpenAiSpeechProviderAdapterTests
{
    [Fact]
    public void SpeechDescriptorsExposeOnlyTheirImplementedPurposes()
    {
        Assert.True(OpenAiSpeechToTextProviderAdapter.PluginDescriptor.TypeSupports(
            ProviderPurpose.SpeechToText));
        Assert.False(OpenAiSpeechToTextProviderAdapter.PluginDescriptor.TypeSupports(
            ProviderPurpose.TextToSpeech));
        Assert.True(OpenAiTextToSpeechProviderAdapter.PluginDescriptor.TypeSupports(
            ProviderPurpose.TextToSpeech));
        Assert.False(OpenAiTextToSpeechProviderAdapter.PluginDescriptor.TypeSupports(
            ProviderPurpose.SpeechToText));

        var catalog = new ProviderAdapterCatalog([
            new OpenAiSpeechToTextProviderAdapter(
                new OpenAiSpeechTransport(new StubFactory(new StubHandler(_ =>
                    throw new InvalidOperationException())))),
            new OpenAiTextToSpeechProviderAdapter(
                new OpenAiSpeechTransport(new StubFactory(new StubHandler(_ =>
                    throw new InvalidOperationException()))))
        ]);
        Assert.IsAssignableFrom<IProviderSpeechToTextCapability>(
            catalog.ResolvePlugin(ProviderTypes.OpenAiSpeechToText));
        Assert.IsAssignableFrom<IProviderTextToSpeechCapability>(
            catalog.ResolvePlugin(ProviderTypes.OpenAiTextToSpeech));
    }

    [Fact]
    public async Task TranscriptionUsesTheOpenAiMultipartContractAndNormalizesResult()
    {
        var handler = new StubHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://speech.invalid/root/v1/audio/transcriptions",
                request.RequestUri!.AbsoluteUri);
            Assert.Equal("multipart/form-data", request.Content!.Headers.ContentType!.MediaType);
            var body = await request.Content.ReadAsByteArrayAsync();
            var text = Encoding.UTF8.GetString(body);
            Assert.Contains("name=file; filename=sample.wav", text, StringComparison.Ordinal);
            Assert.Contains("audio/wav", text, StringComparison.Ordinal);
            Assert.Contains("speech-model", text, StringComparison.Ordinal);
            Assert.Contains("name=response_format", text, StringComparison.Ordinal);
            Assert.Contains("json", text, StringComparison.Ordinal);
            Assert.Contains("name=language", text, StringComparison.Ordinal);
            Assert.Contains("en", text, StringComparison.Ordinal);
            Assert.Contains("wave-bytes", text, StringComparison.Ordinal);
            return Json(HttpStatusCode.OK, """{"text":"  hello world  ","language":" en "}""");
        });
        var adapter = SpeechToText(handler);
        await using var audio = new MemoryStream(Encoding.UTF8.GetBytes("wave-bytes"));

        var result = await adapter.TranscribeAsync(
            SpeechProvider(ProviderTypes.OpenAiSpeechToText),
            new(audio, "audio/wav", "en", "sample.wav"),
            CancellationToken.None);

        Assert.Equal("hello world", result.Text);
        Assert.Equal("en", result.Language);
        Assert.True(audio.CanRead);
    }

    [Fact]
    public async Task WordEmphasisAsksForScoredWordsAndMarksTheTranscript()
    {
        string? form = null;
        var handler = new StubHandler(async request =>
        {
            form = Encoding.UTF8.GetString(await request.Content!.ReadAsByteArrayAsync());
            return Json(HttpStatusCode.OK, """
                {"task":"transcribe","language":"en","duration":1.5,"text":"I really need this, now.","emphasis":"scored",
                 "words":[{"word":"I","start":0.1,"end":0.2,"emphasis":0.05},{"word":"really","start":0.2,"end":0.5,"emphasis":0.66},
                          {"word":"need","start":0.5,"end":0.7,"emphasis":0.62},{"word":"this,","start":0.7,"end":1.0,"emphasis":0.9},
                          {"word":"now.","start":1.1,"end":1.4,"emphasis":0.2}]}
                """);
        });
        var provider = SpeechProvider(ProviderTypes.OpenAiSpeechToText, extra: new() { [SpeechEmphasisSettings.EnabledKey] = true });
        var result = await SpeechToText(handler).TranscribeAsync(provider, new(new MemoryStream([1]), "audio/wav"), CancellationToken.None);

        Assert.Contains("verbose_json", form, StringComparison.Ordinal);
        Assert.Contains("name=\"timestamp_granularities[]\"", form, StringComparison.Ordinal);
        Assert.Contains("name=emphasis", form, StringComparison.Ordinal);
        Assert.Equal("I really need this, now.", result.Text);
        Assert.Equal("I *really need *this**, now.", result.EmphasizedText);
    }

    [Theory]
    [InlineData("no_words")]
    [InlineData("unalignable")]
    [InlineData("audio_too_long")]
    public async Task UnscoredOrDisabledEmphasisLeavesThePlainTranscript(string status)
    {
        var words = """[{"word":"Hi","emphasis":0.99}]""";
        var enabled = SpeechEmphasisSettings.From(SpeechProvider(ProviderTypes.OpenAiSpeechToText,
            extra: new() { [SpeechEmphasisSettings.EnabledKey] = true }));
        var body = JsonDocument.Parse($$"""{"text":"Hi","emphasis":"{{status}}","words":{{words}}}""").RootElement;
        Assert.Null(OpenAiSpeechTransport.ParseTranscription(body, enabled).EmphasizedText);
        var scored = JsonDocument.Parse($$"""{"text":"Hi","emphasis":"scored","words":{{words}}}""").RootElement;
        Assert.Equal("**Hi**", OpenAiSpeechTransport.ParseTranscription(scored, enabled).EmphasizedText);
        Assert.Null(OpenAiSpeechTransport.ParseTranscription(scored).EmphasizedText);
        Assert.Null(SpeechEmphasisSettings.From(SpeechProvider(ProviderTypes.OpenAiSpeechToText)));
    }

    [Theory]
    [InlineData("""{"text":"Hi","emphasis":"scored","words":[{"word":"Hi","emphasis":1.5}]}""")]
    [InlineData("""{"text":"Hi","emphasis":"scored","words":[{"word":"Hi","emphasis":"high"}]}""")]
    [InlineData("""{"text":"Hi","emphasis":"scored","words":[{"emphasis":0.5}]}""")]
    [InlineData("""{"text":"Hi","emphasis":"scored","words":{"word":"Hi"}}""")]
    [InlineData("""{"text":"Hi","emphasis":7,"words":[]}""")]
    [InlineData("""{"text":"Hi","emphasis":"scored","words":[{"word":"Hi"}]}""")]
    [InlineData("""{"text":"Hi","emphasis":"scored","emphasis":"no_words","words":[{"word":"Hi","emphasis":0.9}]}""")]
    public void MalformedEmphasisIsAProtocolFailure(string json)
    {
        var enabled = new SpeechEmphasisSettings(0.6, 0.75);
        Assert.Throws<ProviderProtocolException>(() =>
            OpenAiSpeechTransport.ParseTranscription(JsonDocument.Parse(json).RootElement, enabled));
    }

    [Fact]
    public void EmphasisThresholdsDefaultAndRejectStoredValuesOutsideTheirRange()
    {
        ProviderConfig With(Dictionary<string, object?> fields) => SpeechProvider(ProviderTypes.OpenAiSpeechToText,
            extra: new(fields) { [SpeechEmphasisSettings.EnabledKey] = true });
        Assert.Equal(new SpeechEmphasisSettings(0.6, 0.75), SpeechEmphasisSettings.From(With([])));
        Assert.Equal(new SpeechEmphasisSettings(0.5, 0.9), SpeechEmphasisSettings.From(With(new()
            { [SpeechEmphasisSettings.EmphasisKey] = 50, [SpeechEmphasisSettings.StrongKey] = 90 })));
        foreach (var invalid in new object[] { 0, 101, 55.5, "60" })
            Assert.Throws<InvalidOperationException>(() => SpeechEmphasisSettings.From(With(new() { [SpeechEmphasisSettings.EmphasisKey] = invalid })));
        Assert.Null(SpeechEmphasisSettings.From(SpeechProvider(ProviderTypes.OpenAiTextToSpeech,
            extra: new() { [SpeechEmphasisSettings.EnabledKey] = true })));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t ")]
    public async Task TranscriptionKeepsAValidNoSpeechResponseAsCanonicalEmptyText(string text)
    {
        var response = JsonSerializer.Serialize(new { text, language = " en ", words = Array.Empty<object>(), segments = Array.Empty<object>() });
        var adapter = SpeechToText(new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, response))));
        await using var audio = new MemoryStream(WaveAudioValidationTests.Wave());
        var result = await adapter.TranscribeAsync(SpeechProvider(ProviderTypes.OpenAiSpeechToText),
            new(audio, "audio/wav"), CancellationToken.None);
        Assert.Equal(string.Empty, result.Text);
        Assert.Equal("en", result.Language);
        Assert.Same(result, ProviderSpeechContract.Validate(result));
        Assert.True(audio.CanRead);
    }

    [Fact]
    public void NoSpeechAcceptanceRetainsTranscriptionMetadataBoundsAndNonemptySpeechInput()
    {
        Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate((ProviderSpeechToTextResult?)null));
        foreach (var invalid in new[] { null, " ", "\r\n", new string('x', 20_001), "a\0b", "a\uD800b", "a\uDC00b" })
            Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate(new ProviderSpeechToTextResult(invalid!)));
        foreach (var language in new[] { "", " ", new string('x', ProviderSpeechContract.MaxLanguageLength + 1), "a\0b", "a\uD800b" })
            Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate(new ProviderSpeechToTextResult("", language)));
        Assert.Equal(20_000, ProviderSpeechContract.Validate(new ProviderSpeechToTextResult(new string('x', 20_000))).Text.Length);
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(new ProviderTextToSpeechRequest("")));
    }

    [Fact]
    public async Task SynthesisUsesConfiguredVoiceAndStreamsWaveAudio()
    {
        var expected = WaveAudioValidationTests.Wave();
        var handler = new StubHandler(async request =>
        {
            Assert.Equal("https://speech.invalid/root/v1/audio/speech",
                request.RequestUri!.AbsoluteUri);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal("speech-model", payload.RootElement.GetProperty("model").GetString());
            Assert.Equal("Speak clearly.", payload.RootElement.GetProperty("input").GetString());
            Assert.Equal("claudia", payload.RootElement.GetProperty("voice").GetString());
            Assert.Equal("wav", payload.RootElement.GetProperty("response_format").GetString());
            // A standalone request sends no context_id at all.
            Assert.False(payload.RootElement.TryGetProperty("context_id", out _));
            Assert.False(payload.RootElement.TryGetProperty("expression", out _));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expected)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            return response;
        });
        var adapter = TextToSpeech(handler);
        await using var output = new MemoryStream();

        var result = await adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, defaultVoice: "claudia"),
            new("Speak clearly."), output, CancellationToken.None);

        Assert.Equal("audio/wav", result.MediaType);
        Assert.Equal(expected, output.ToArray());
    }

    [Fact]
    public async Task SynthesisSendsTheReplyContextId()
    {
        var handler = new StubHandler(async request =>
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal("reply-1", payload.RootElement.GetProperty("context_id").GetString());
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(WaveAudioValidationTests.Wave())
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            return response;
        });
        await using var output = new MemoryStream();

        await TextToSpeech(handler).SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, defaultVoice: "claudia"),
            new("Speak clearly.", ContextId: "reply-1"), output, CancellationToken.None);

        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(
            new ProviderTextToSpeechRequest("Speak.", ContextId: new string('x', ProviderSpeechContract.MaxContextIdLength + 1))));
    }

    [Fact]
    public async Task OptedInProviderReceivesAllThirteenNativeStrengthsThroughTheSpeechService()
    {
        const string text = "Keep *the exact words* and their punctuation.";
        var audio = WaveAudioValidationTests.Wave();
        var provider = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "default-voice", zonosExpression: true);
        var owner = Guid.NewGuid();
        var expression = new ProviderZonosExpression(Valence: -1, Arousal: 1, Projection: -0.2, Pace: 0,
            Chatty: 0.3, Lively: -0.4, Hesitant: -0.5, Happy: 0, Sad: 0.2, Calm: 1, Angry: 0.6, Scared: 0.4, Confused: 0.9);
        var expected = new Dictionary<string, double>
        {
            ["valence"] = -1,
            ["arousal"] = 1,
            ["projection"] = -0.2,
            ["pace"] = 0,
            ["chatty"] = 0.3,
            ["lively"] = -0.4,
            ["hesitant"] = -0.5,
            ["happy"] = 0,
            ["sad"] = 0.2,
            ["calm"] = 1,
            ["angry"] = 0.6,
            ["scared"] = 0.4,
            ["confused"] = 0.9,
        };
        var adapter = TextToSpeech(new StubHandler(async request =>
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal(text, payload.RootElement.GetProperty("input").GetString());
            Assert.Equal("chosen-voice", payload.RootElement.GetProperty("voice").GetString());
            Assert.Equal("reply-1", payload.RootElement.GetProperty("context_id").GetString());
            Assert.Equal("wav", payload.RootElement.GetProperty("response_format").GetString());
            var controls = payload.RootElement.GetProperty("expression");
            Assert.Equal(expected.Count, controls.EnumerateObject().Count());
            foreach (var (key, value) in expected)
                Assert.Equal(value, controls.GetProperty(key).GetDouble());
            return Audio(audio, "audio/wav");
        }));
        var service = new ProviderSpeechService(new StaticSpeechRegistry(owner, provider, provider), new ProviderAdapterCatalog([adapter]));
        await using var output = new MemoryStream();

        var result = await service.SynthesizeAsync(owner,
            new(text, Voice: "chosen-voice", ContextId: "reply-1", Expression: expression), output, CancellationToken.None);

        Assert.Equal("audio/wav", result.MediaType);
        Assert.Equal(audio, output.ToArray());
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, null, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ExpressionRequiresOptInAndAtLeastOneSuppliedAxis(bool? enabled, bool? hasPace, bool sent)
    {
        var adapter = TextToSpeech(new StubHandler(async request =>
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal(sent, payload.RootElement.TryGetProperty("expression", out var controls));
            Assert.Equal(sent, request.Options.TryGetValue(ProviderHttp.SameOriginOnlyOption, out var sameOrigin) && sameOrigin);
            if (sent)
            {
                var axis = Assert.Single(controls.EnumerateObject());
                Assert.Equal("pace", axis.Name);
                Assert.Equal(0.0, axis.Value.GetDouble());
            }
            return Audio(WaveAudioValidationTests.Wave(), "audio/wav");
        }));
        var provider = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "claudia", zonosExpression: enabled);
        var expression = hasPace is null ? null : new ProviderZonosExpression(Pace: hasPace.Value ? 0 : null);
        await using var output = new MemoryStream();
        await adapter.SynthesizeAsync(provider, new("Speak clearly.", Expression: expression), output, CancellationToken.None);
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, "0.5", true)]
    [InlineData(true, null, false)]
    [InlineData(true, "0.7", false)]
    [InlineData(true, "0.5, 0.5", false)]
    public async Task GainRequiresOptInAndAcknowledgesOneResponseWithoutResynthesis(
        bool enabled, string? acknowledgement, bool? expected)
    {
        var audio = WaveAudioValidationTests.Wave();
        var calls = 0;
        var selections = 0;
        var adapter = TextToSpeech(new StubHandler(async request =>
        {
            calls++;
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal("same-reply", payload.RootElement.GetProperty("context_id").GetString());
            Assert.Equal(enabled, payload.RootElement.TryGetProperty("output_gain", out var gain));
            Assert.False(payload.RootElement.TryGetProperty("expression", out _));
            Assert.Equal(enabled,
                request.Options.TryGetValue(ProviderHttp.SameOriginOnlyOption, out var sameOrigin) && sameOrigin);
            if (enabled) Assert.Equal(0.5, gain.GetDouble());
            var response = Audio(audio, "audio/wav");
            if (acknowledgement is not null) response.Headers.TryAddWithoutValidation("X-Output-Gain", acknowledgement);
            return response;
        }));
        var provider = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "claudia", zonosOutputGain: enabled);
        var owner = Guid.NewGuid();
        var service = new ProviderSpeechService(new StaticSpeechRegistry(owner, provider, provider), new ProviderAdapterCatalog([adapter]));
        await using var output = new MemoryStream();

        var result = await service.SynthesizeAsync(owner, new("Speak softly.", ContextId: "same-reply"), output,
            CancellationToken.None, (controls, _) =>
            {
                selections++;
                Assert.Equal(VoiceSynthesisControls.OutputGain, controls);
                return Task.FromResult<VoiceSynthesisDecision?>(new(new(Pace: 0.4), 0.5));
            });

        Assert.Equal(1, calls);
        Assert.Equal(enabled ? 1 : 0, selections);
        Assert.Equal(expected, result.OutputGainAcknowledged);
        Assert.Equal(audio, output.ToArray());
    }

    [Fact]
    public async Task InvalidExpressionStrengthsFailBeforeProviderHttp()
    {
        var adapter = TextToSpeech(new StubHandler(_ => throw new InvalidOperationException("No provider call is expected.")));
        var provider = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "claudia", zonosExpression: true);
        var invalid = new ProviderZonosExpression[]
        {
            new(Valence: double.NaN), new(Arousal: double.PositiveInfinity), new(Pace: double.NegativeInfinity),
            new(Projection: -1.01), new(Chatty: 1.01), new(Lively: double.MaxValue), new(Hesitant: -double.MaxValue),
            new(Happy: -0.01), new(Sad: 1.01), new(Calm: -0.01), new(Angry: 1.01), new(Scared: -0.01), new(Confused: 1.01),
        };
        await using var output = new MemoryStream();
        foreach (var expression in invalid)
            await Assert.ThrowsAsync<ArgumentException>(() => adapter.SynthesizeAsync(provider,
                new("Speak clearly.", Expression: expression), output, CancellationToken.None));
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public async Task RejectedExpressionDoesNotRetryWithoutSteering()
    {
        var calls = 0;
        var adapter = TextToSpeech(new StubHandler(async request =>
        {
            calls++;
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal(0.4, payload.RootElement.GetProperty("expression").GetProperty("valence").GetDouble());
            return Json(HttpStatusCode.UnprocessableEntity, "{}");
        }));
        await using var output = new MemoryStream();
        var failure = await Assert.ThrowsAsync<ProviderUnavailableException>(() => adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice", zonosExpression: true),
            new("Speak clearly.", Expression: new(Valence: 0.4)), output, CancellationToken.None));
        Assert.Contains("HTTP 422", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
        Assert.Empty(output.ToArray());
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", true)]
    [InlineData("null", true)]
    [InlineData("\"true\"", false)]
    [InlineData("1", false)]
    public void ZonosExpressionUsesTheExistingStrictBooleanConfigurationBoundary(string value, bool accepted)
    {
        using var input = JsonDocument.Parse("{\"baseUrl\":\"https://speech.invalid/\",\"defaultVoice\":\"claudia\",\"zonosExpression\":" + value + "}");
        Assert.Equal(accepted, ProviderConfiguration.TryNormalize(OpenAiTextToSpeechProviderAdapter.PluginDescriptor,
            input.RootElement, out _, out _));
        Assert.DoesNotContain(OpenAiSpeechToTextProviderAdapter.PluginDescriptor.ConfigurationFields,
            field => field.Key == OpenAiSpeechProviderConfiguration.ZonosExpressionKey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task AsteriskRemovalRequiresExplicitProviderSelection(bool? enabled)
    {
        const string original = "*in a low tone* Keep **these words**, [laugh] and `2 * 3`.";
        var adapter = TextToSpeech(new StubHandler(async request =>
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal(original, payload.RootElement.GetProperty("input").GetString());
            return Audio(WaveAudioValidationTests.Wave(), "audio/wav");
        }));
        await using var destination = new MemoryStream();
        await adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "claudia", enabled),
            new(original), destination, CancellationToken.None);
    }

    [Theory]
    [InlineData("*in a low tone* Hello, **dear friend**.", "in a low tone Hello, dear friend.")]
    [InlineData("*laughs* [laugh] [chuckle] [whispering]", "laughs [laugh] [chuckle] [whispering]")]
    [InlineData("`2 * 3` _words_ [link](https://example.invalid)", "`2  3` _words_ [link](https://example.invalid)")]
    [InlineData("* hello *", " hello ")]
    [InlineData("Hello 😀 ＊ ★ ✱ **world**.", "Hello 😀 ＊ ★ ✱ world.")]
    public async Task SelectedRemovalChangesOnlyAsciiAsterisksInTheOutgoingCopy(string original, string expected)
    {
        var provider = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "claudia", true);
        var configuration = provider.ConfigurationJson;
        var input = new ProviderTextToSpeechRequest(original, "chosen-voice");
        var adapter = TextToSpeech(new StubHandler(async request =>
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal(expected, payload.RootElement.GetProperty("input").GetString());
            Assert.Equal(provider.Model, payload.RootElement.GetProperty("model").GetString());
            Assert.Equal("chosen-voice", payload.RootElement.GetProperty("voice").GetString());
            Assert.Equal("wav", payload.RootElement.GetProperty("response_format").GetString());
            return Audio(WaveAudioValidationTests.Wave(), "audio/wav");
        }));
        await using var destination = new MemoryStream();
        await adapter.SynthesizeAsync(provider, input, destination, CancellationToken.None);
        Assert.Equal(original, input.Text);
        Assert.Equal(configuration, provider.ConfigurationJson);
    }

    [Theory]
    [InlineData("***")]
    [InlineData("** **")]
    public async Task RemovalWithNoRemainingTextFailsBeforeProviderHttp(string text)
    {
        var calls = 0;
        var adapter = TextToSpeech(new StubHandler(_ =>
        {
            calls++;
            return Task.FromResult(Audio(WaveAudioValidationTests.Wave(), "audio/wav"));
        }));
        await using var destination = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "claudia", true),
            new(text), destination, CancellationToken.None));
        Assert.Equal(0, calls);
        Assert.Empty(destination.ToArray());
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", true)]
    [InlineData("null", true)]
    [InlineData("\"true\"", false)]
    [InlineData("1", false)]
    public void AsteriskRemovalUsesTheExistingStrictBooleanConfigurationBoundary(string value, bool accepted)
    {
        using var input = JsonDocument.Parse("{\"baseUrl\":\"https://speech.invalid/\",\"defaultVoice\":\"claudia\",\"removeAsterisks\":" + value + "}");
        Assert.Equal(accepted, ProviderConfiguration.TryNormalize(OpenAiTextToSpeechProviderAdapter.PluginDescriptor,
            input.RootElement, out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application/octet-stream")]
    [InlineData("audio/wav")]
    [InlineData("audio/x-wav")]
    [InlineData("audio/wave")]
    [InlineData("audio/vnd.wave")]
    [InlineData("AUDIO/WAV")]
    public async Task SynthesisNormalizesValidatedWaveMediaTypes(string? mediaType)
    {
        var expected = WaveAudioValidationTests.Wave();
        var adapter = TextToSpeech(new StubHandler(_ => Task.FromResult(Audio(expected, mediaType))));
        await using var output = new MemoryStream();
        var result = await adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice"),
            new("hello"), output, CancellationToken.None);
        Assert.Equal("audio/wav", result.MediaType);
        Assert.Equal(expected, output.ToArray());
    }

    [Theory]
    [InlineData("audio/mpeg")]
    [InlineData("audio/pcm")]
    [InlineData("audio/ogg")]
    [InlineData("text/html")]
    public async Task SynthesisRejectsAResponseFormatThatDiffersFromTheWaveRequest(string mediaType)
    {
        var adapter = TextToSpeech(new StubHandler(_ => Task.FromResult(
            Audio(WaveAudioValidationTests.Wave(), mediaType))));
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice"),
            new("hello"), output, CancellationToken.None));
        Assert.Empty(output.ToArray());
    }

    [Theory]
    [InlineData("audio/wav")]
    [InlineData("application/octet-stream")]
    [InlineData(null)]
    public async Task SynthesisRejectsMalformedAudioEvenWhenItsHeaderClaimsWave(string? mediaType)
    {
        foreach (var malformed in new[]
                 {
                     Array.Empty<byte>(), new byte[] { 82, 73, 70, 70, 1, 2, 3, 4 }, new byte[] { 1, 2, 3 },
                     "{\"error\":\"provider failed\"}"u8.ToArray(),
                     WaveAudioValidationTests.Wave()[..^1]
                 })
        {
            var adapter = TextToSpeech(new StubHandler(_ => Task.FromResult(Audio(malformed, mediaType))));
            await using var output = new MemoryStream();
            var failure = await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.SynthesizeAsync(
                SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice"),
                new("hello"), output, CancellationToken.None));
            Assert.DoesNotContain("provider failed", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SynthesisKeepsCancellationAndProviderResponseOwnership()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new CancellingReadStream(cancellation);
        var adapter = TextToSpeech(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        })));
        await using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice"),
            new("hello"), output, cancellation.Token));
        Assert.True(stream.Disposed);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public async Task SynthesisEnforcesTheByteLimitWithoutAContentLengthHeader()
    {
        using var stream = new GeneratedWaveReadStream(ProviderSpeechContract.MaxAudioBytes + 1);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        Assert.Null(response.Content.Headers.ContentLength);
        var adapter = TextToSpeech(new StubHandler(_ => Task.FromResult(response)));
        var failure = await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice"),
            new("hello"), Stream.Null, CancellationToken.None));
        Assert.Contains("25 MiB", failure.Message, StringComparison.Ordinal);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task SynthesisHandlesNonseekableOneByteReads()
    {
        var expected = WaveAudioValidationTests.Wave();
        using var stream = new GeneratedWaveReadStream(expected.Length, maximumRead: 1, streamingLengths: false);
        var adapter = TextToSpeech(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        })));
        await using var output = new MemoryStream();
        await adapter.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice"),
            new("hello"), output, CancellationToken.None);
        Assert.Equal(expected, output.ToArray());
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task SpeechTransportsRejectMalformedAndUnboundedProviderOutput()
    {
        var malformed = SpeechToText(new StubHandler(_ =>
            Task.FromResult(Json(HttpStatusCode.OK, """{"language":"en"}"""))));
        await using var audio = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<ProviderProtocolException>(() => malformed.TranscribeAsync(
            SpeechProvider(ProviderTypes.OpenAiSpeechToText),
            new(audio, "audio/wav"), CancellationToken.None));

        var oversized = TextToSpeech(new StubHandler(_ =>
        {
            var content = new ByteArrayContent([]);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            content.Headers.ContentLength = ProviderSpeechContract.MaxAudioBytes + 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            });
        }));
        await using var destination = new MemoryStream();
        await Assert.ThrowsAsync<ProviderProtocolException>(() => oversized.SynthesizeAsync(
            SpeechProvider(ProviderTypes.OpenAiTextToSpeech, defaultVoice: "voice"),
            new("hello"), destination, CancellationToken.None));
    }

    // The transcription bound (64 KiB) holds when the body only streams past it; a body cut short is invalid JSON.
    [Fact]
    public async Task TranscriptionsOverTheBoundOrCutShortAreProtocolFailures()
    {
        var valid = "{\"text\":\"hello\"}";
        async Task<ProviderProtocolException> Fails(string body)
        {
            var adapter = SpeechToText(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(body))) })));
            await using var audio = new MemoryStream([1, 2, 3]);
            return await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.TranscribeAsync(
                SpeechProvider(ProviderTypes.OpenAiSpeechToText), new(audio, "audio/wav"), CancellationToken.None));
        }
        Assert.Contains("64 KiB", (await Fails(valid + new string(' ', ProviderSpeechContract.MaxTranscriptionBytes))).Message,
            StringComparison.Ordinal);
        Assert.Contains("invalid JSON", (await Fails(valid[..^2])).Message, StringComparison.Ordinal);
        var inside = SpeechToText(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(
                valid + new string(' ', ProviderSpeechContract.MaxTranscriptionBytes - valid.Length))))
        })));
        await using var exact = new MemoryStream([1, 2, 3]);
        Assert.Equal("hello", (await inside.TranscribeAsync(SpeechProvider(ProviderTypes.OpenAiSpeechToText),
            new(exact, "audio/wav"), CancellationToken.None)).Text);
    }

    [Theory]
    [InlineData("{\"text\":\"before\\u0000after\"}")]
    [InlineData("{\"text\":\"\\uD800\"}")]
    [InlineData("{\"text\":\"\\uDC00\"}")]
    [InlineData("{\"text\":\"valid\",\"language\":\"\\uD800\"}")]
    [InlineData("{\"text\":\"valid\",\"language\":\"a\\u0000b\"}")]
    public async Task InvalidTranscriptionTextIsContainedAtTheProviderBoundary(string json)
    {
        var adapter = SpeechToText(new StubHandler(_ =>
            Task.FromResult(Json(HttpStatusCode.OK, json))));
        await using var audio = new MemoryStream([1, 2, 3]);
        var failure = await Assert.ThrowsAsync<ProviderProtocolException>(() => adapter.TranscribeAsync(
            SpeechProvider(ProviderTypes.OpenAiSpeechToText), new(audio, "audio/wav"), CancellationToken.None));
        Assert.True(TextBounds.IsPersistable(failure.Message));
        Assert.DoesNotContain("before", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"text\":\"one\",\"text\":\"two\"}")]
    [InlineData("{\"text\":\"valid\",\"language\":\"en\",\"language\":null}")]
    [InlineData("{\"text\":\"valid\",\"language\":123}")]
    [InlineData("{\"text\":\"valid\",\"language\":false}")]
    [InlineData("{\"text\":\"valid\",\"language\":{}}")]
    [InlineData("{\"text\":null}")]
    [InlineData("{\"text\":false}")]
    [InlineData("{\"text\":123}")]
    [InlineData("{\"text\":\"\",\"text\":\"\"}")]
    [InlineData("{\"text\":\"\",\"language\":false}")]
    [InlineData("{\"text\":\"\",\"language\":\"en\",\"language\":null}")]
    [InlineData("{\"text\":\"\",\"language\":\"\\uD800\"}")]
    public void TranscriptionRejectsAmbiguousOrInvalidRecognizedFields(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<ProviderProtocolException>(() => OpenAiSpeechTransport.ParseTranscription(document.RootElement));
    }

    [Theory]
    [InlineData("{\"text\":\" valid \"}")]
    [InlineData("{\"text\":\" valid \",\"language\":null}")]
    [InlineData("{\"text\":\" valid \",\"language\":\" \"}")]
    [InlineData("{\"text\":\" valid \",\"duration\":10.5}")]
    public void TranscriptionPreservesOptionalUnknownOrEmptyLanguage(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(new ProviderSpeechToTextResult("valid"), OpenAiSpeechTransport.ParseTranscription(document.RootElement));
    }

    [Fact]
    public void SpeechTextContractsRejectInvalidScalarsWithoutRejectingLiteralEscapes()
    {
        foreach (var invalid in new[] { 0, 0xD800, 0xDC00 })
        {
            var text = "a" + (char)invalid + "b";
            Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(new ProviderTextToSpeechRequest(text)));
            Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate(new ProviderSpeechToTextResult(text)));
        }
        const string valid = "hello 😀 and literal \\u0000";
        Assert.Equal(valid, ProviderSpeechContract.Validate(new ProviderTextToSpeechRequest(valid)).Text);
        Assert.Equal(valid, ProviderSpeechContract.Validate(new ProviderSpeechToTextResult(valid)).Text);
    }

    [Fact]
    public void SpeechContractsRejectUnsafeInputsAndMetadata()
    {
        using var unreadable = new MemoryStream();
        unreadable.Dispose();
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(
            new ProviderSpeechToTextRequest(unreadable, "audio/wav")));
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(
            new ProviderSpeechToTextRequest(new MemoryStream(), "text/plain")));
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(
            new ProviderSpeechToTextRequest(
                new MemoryStream(), "audio/wav", FileName: "..\\audio.wav")));
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(
            new ProviderTextToSpeechRequest("  ")));
        Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate(
            new ProviderSpeechAudio("text/plain")));
    }

    [Theory]
    [InlineData("audio/")]
    [InlineData("audio/*")]
    [InlineData("audio/not a valid subtype")]
    public void MalformedAudioMediaTypeFailsAtTheContractInsteadOfDuringHeaderConstruction(string mediaType)
    {
        using var audio = new MemoryStream([1, 2, 3]);
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(new ProviderSpeechToTextRequest(audio, mediaType)));
        Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate(new ProviderSpeechAudio(mediaType)));
    }

    [Theory]
    [InlineData("audio/wav;rate=16000")]
    [InlineData("audio/wav;invalid")]
    public void SpeechMediaTypePreservesParametersAcceptedByTheTargetHeaderParser(string mediaType)
    {
        using var audio = new MemoryStream([1, 2, 3]);
        Assert.Equal(mediaType, ProviderSpeechContract.Validate(new ProviderSpeechToTextRequest(audio, mediaType)).MediaType);
    }

    [Fact]
    public void SpeechFilenameAndMediaTypeMustRetainValidUnicode()
    {
        using var audio = new MemoryStream([1, 2, 3]);
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(
            new ProviderSpeechToTextRequest(audio, "audio/wav", FileName: "bad\uD800.wav")));
        Assert.Throws<ArgumentException>(() => ProviderSpeechContract.Validate(new ProviderSpeechToTextRequest(audio, "audio/\uD800")));
        Assert.Equal("sample 🎵.wav", ProviderSpeechContract.Validate(
            new ProviderSpeechToTextRequest(audio, "audio/wav", FileName: "sample 🎵.wav")).FileName);
    }

    [Fact]
    public async Task SpeechServiceResolvesIndependentOwnerDefaults()
    {
        var ownerId = Guid.NewGuid();
        var stt = SpeechProvider(ProviderTypes.OpenAiSpeechToText);
        var tts = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, defaultVoice: "claudia");
        var handler = new StubHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/transcriptions", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"text":"heard"}""");
            _ = await request.Content!.ReadAsByteArrayAsync();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(WaveAudioValidationTests.Wave())
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            return response;
        });
        var factory = new StubFactory(handler);
        var service = new ProviderSpeechService(
            new StaticSpeechRegistry(ownerId, stt, tts),
            new ProviderAdapterCatalog([
                new OpenAiSpeechToTextProviderAdapter(new(factory)),
                new OpenAiTextToSpeechProviderAdapter(new(factory))
            ]));
        await using var input = new MemoryStream([4, 5, 6]);
        await using var output = new MemoryStream();

        var transcription = await service.TranscribeAsync(
            ownerId, new(input, "audio/wav"), CancellationToken.None);
        var audio = await service.SynthesizeAsync(
            ownerId, new("reply"), output, CancellationToken.None);

        Assert.Equal("heard", transcription.Text);
        Assert.Equal("audio/wav", audio.MediaType);
        Assert.Equal(WaveAudioValidationTests.Wave(), output.ToArray());
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.TranscribeAsync(
            Guid.NewGuid(), new(new MemoryStream([1]), "audio/wav"), CancellationToken.None));
    }

    [Fact]
    public async Task FailuresSayWhatAnAdministratorCanCheck()
    {
        var provider = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice");
        async Task<string> Synthesis(Func<HttpRequestMessage, Task<HttpResponseMessage>> response)
        {
            await using var output = new MemoryStream();
            return (await Assert.ThrowsAsync<ProviderUnavailableException>(() => TextToSpeech(new StubHandler(response))
                .SynthesizeAsync(provider, new("hello"), output, CancellationToken.None))).Message;
        }
        Assert.Equal("Text-to-speech provider returned HTTP 401 (Unauthorized). An Administrator can check the provider's credential in Settings → Providers.",
            await Synthesis(_ => Task.FromResult(Json(HttpStatusCode.Unauthorized, "{}"))));
        Assert.Equal("Text-to-speech provider returned HTTP 404 (NotFound). An Administrator can check the provider's base URL in Settings → Providers.",
            await Synthesis(_ => Task.FromResult(Json(HttpStatusCode.NotFound, "{}"))));
        Assert.Equal("Text-to-speech provider returned HTTP 500 (InternalServerError).",
            await Synthesis(_ => Task.FromResult(Json(HttpStatusCode.InternalServerError, "{}"))));
        Assert.Equal("Text-to-speech provider could not be reached (the connection failed); no speech was synthesized. "
            + "An Administrator can check that the server is running and the provider's base URL in Settings → Providers.",
            await Synthesis(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));

        var transcription = await Assert.ThrowsAsync<ProviderUnavailableException>(() => SpeechToText(
                new StubHandler(_ => Task.FromResult(Json(HttpStatusCode.Forbidden, "{}"))))
            .TranscribeAsync(SpeechProvider(ProviderTypes.OpenAiSpeechToText), new(new MemoryStream([1]), "audio/wav"), CancellationToken.None));
        Assert.Equal("Speech-to-text provider returned HTTP 403 (Forbidden). An Administrator can check the provider's credential in Settings → Providers.",
            transcription.Message);

        // Without a default, the failure says where one is set.
        var service = new ProviderSpeechService(
            new StaticSpeechRegistry(Guid.NewGuid(), provider, provider),
            new ProviderAdapterCatalog([TextToSpeech(new StubHandler(_ => throw new InvalidOperationException("No request is expected.")))]));
        await using var unused = new MemoryStream();
        Assert.Equal("No enabled speech-to-text default provider is configured. An Administrator can set one in Settings → Providers.",
            (await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.TranscribeAsync(
                Guid.NewGuid(), new(new MemoryStream([1]), "audio/wav"), CancellationToken.None))).Message);
        Assert.Equal("No enabled text-to-speech default provider is configured; no speech was synthesized. An Administrator can set one in Settings → Providers.",
            (await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.SynthesizeAsync(
                Guid.NewGuid(), new("reply"), unused, CancellationToken.None))).Message);
    }

    [Fact]
    public async Task HealthAsksForTheModelListAndCountsAnyAnswerButARefusedCredentialAsReachable()
    {
        foreach (var descriptor in new[] { OpenAiSpeechToTextProviderAdapter.PluginDescriptor, OpenAiTextToSpeechProviderAdapter.PluginDescriptor })
        {
            Assert.True(descriptor.Supports(ProviderCapabilities.Health));
            Assert.Contains("health", descriptor.CapabilityNames);
        }
        var stt = SpeechProvider(ProviderTypes.OpenAiSpeechToText);
        var tts = SpeechProvider(ProviderTypes.OpenAiTextToSpeech, "voice");
        var token = TestContext.Current.CancellationToken;

        // Many speech servers have no model list: 404, like any other answer below 500, shows a working server at this address.
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed })
        {
            var requests = new List<(HttpMethod Method, string Uri)>();
            var handler = new StubHandler(request =>
            {
                requests.Add((request.Method, request.RequestUri!.AbsoluteUri));
                return Task.FromResult(Json(status, "sensitive body"));
            });
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Reachable), await SpeechToText(handler).GetHealthAsync(stt, token));
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Reachable), await TextToSpeech(handler).GetHealthAsync(tts, token));
            Assert.Equal([(HttpMethod.Get, "https://speech.invalid/root/v1/models"), (HttpMethod.Get, "https://speech.invalid/root/v1/models")], requests);
        }

        // A 5xx is a server responding with an error, not a reachable service: unavailable, with the status as the reason.
        foreach (var status in new[] { HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable })
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                    $"The server answered GET /v1/models with HTTP {(int)status}: it is responding with an error. It may be starting or overloaded; check the server."),
                await SpeechToText(new StubHandler(_ => Task.FromResult(Json(status, "sensitive body")))).GetHealthAsync(stt, token));

        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
        {
            var refused = await TextToSpeech(new StubHandler(_ => Task.FromResult(Json(status, "sensitive body")))).GetHealthAsync(tts, token);
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                $"The server answered GET /v1/models with HTTP {(int)status}. It requires authentication: check the provider's credential in Settings → Providers."), refused);
        }

        var failures = new (HttpRequestError Error, string Reason)[]
        {
            (HttpRequestError.NameResolutionError, "its host name did not resolve"),
            (HttpRequestError.ConnectionError, "the connection was refused or timed out"),
            (HttpRequestError.SecureConnectionError, "the TLS connection failed; check the https address and the server's certificate"),
        };
        foreach (var (error, reason) in failures)
            Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
                    $"The server could not be reached: {reason}. Check that it is running and the Base URL in Settings → Providers."),
                await SpeechToText(new StubHandler(_ => throw new HttpRequestException(error, "sensitive speech.invalid text"))).GetHealthAsync(stt, token));

        Assert.Equal("The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers. Nothing was sent to the server.",
            (await SpeechToText(new StubHandler(_ => throw new ProviderCredentialUnavailableException(
                "The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers."))).GetHealthAsync(stt, token)).Detail);

        // The deadline is the provider's own timeout when that is shorter than the 3 s bound; the caller's cancellation is not a health answer.
        Assert.Equal(TimeSpan.FromSeconds(3), OpenAiSpeechTransport.HealthTimeout);
        var slow = await SpeechToText(new HangingHandler()).GetHealthAsync(stt with { RequestTimeout = TimeSpan.FromMilliseconds(50) }, token);
        Assert.Equal(new ProviderHealthStatus(ProviderHealthState.Unavailable,
            "The server did not answer GET /v1/models within 0.05 s. It may be starting, overloaded or unreachable at this address."), slow);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SpeechToText(new HangingHandler()).GetHealthAsync(stt, cancelled.Token));
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void TheBaseUrlHelpSaysToLeaveOutV1()
    {
        foreach (var descriptor in new[] { OpenAiSpeechToTextProviderAdapter.PluginDescriptor, OpenAiTextToSpeechProviderAdapter.PluginDescriptor })
            Assert.Contains("without /v1", descriptor.ConfigurationFields.Single(field => field.Key == "baseUrl").HelpText, StringComparison.Ordinal);
    }

    private static OpenAiSpeechToTextProviderAdapter SpeechToText(HttpMessageHandler handler)
    {
        var factory = new StubFactory(handler);
        return new(new(factory));
    }

    private static OpenAiTextToSpeechProviderAdapter TextToSpeech(HttpMessageHandler handler)
    {
        var factory = new StubFactory(handler);
        return new(new(factory));
    }

    private static ProviderConfig SpeechProvider(string type, string? defaultVoice = null, bool? removeAsterisks = null,
        bool? zonosExpression = null, bool? zonosOutputGain = null, Dictionary<string, object?>? extra = null)
    {
        var fields = new Dictionary<string, object?>(extra ?? []) { ["baseUrl"] = "https://speech.invalid/root/" };
        if (defaultVoice is not null) fields["defaultVoice"] = defaultVoice;
        if (removeAsterisks.HasValue) fields["removeAsterisks"] = removeAsterisks.Value;
        if (zonosExpression.HasValue) fields[OpenAiSpeechProviderConfiguration.ZonosExpressionKey] = zonosExpression.Value;
        if (zonosOutputGain.HasValue) fields[OpenAiSpeechProviderConfiguration.ZonosOutputGainKey] = zonosOutputGain.Value;
        var configuration = JsonSerializer.Serialize(fields);
        return new(
            Guid.NewGuid(), Guid.NewGuid(), "Speech", type,
            new Uri("https://speech.invalid/root/"), "speech-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: configuration);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Audio(byte[] content, string? mediaType)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        if (mediaType is not null) response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return response;
    }

    private sealed class CancellingReadStream(CancellationTokenSource cancellation) : Stream
    {
        internal bool Disposed { get; private set; }
        public override bool CanRead => !Disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The linked provider token must be cancelled.");
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class GeneratedWaveReadStream : Stream
    {
        private readonly byte[] _header = WaveAudioValidationTests.Wave()[..44];
        private readonly int _length;
        private readonly int _maximumRead;
        private int _position;
        internal bool Disposed { get; private set; }

        internal GeneratedWaveReadStream(int length, int maximumRead = 16 * 1024, bool streamingLengths = true)
        {
            _length = length;
            _maximumRead = maximumRead;
            if (streamingLengths)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_header.AsSpan(4), uint.MaxValue);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_header.AsSpan(40), uint.MaxValue);
            }
        }
        public override bool CanRead => !Disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = Math.Min(Math.Min(buffer.Length, _maximumRead), _length - _position);
            buffer.Span[..read].Clear();
            if (_position < _header.Length)
            {
                var fromHeader = Math.Min(read, _header.Length - _position);
                _header.AsSpan(_position, fromHeader).CopyTo(buffer.Span);
            }
            _position += read;
            return ValueTask.FromResult(read);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class StaticSpeechRegistry(
        Guid ownerId,
        ProviderConfig speechToText,
        ProviderConfig textToSpeech) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(
            Guid requestedOwnerId, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultChatAsync(
            Guid requestedOwnerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(
            Guid requestedOwnerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultSpeechToTextAsync(
            Guid requestedOwnerId, CancellationToken cancellationToken) =>
            Task.FromResult(requestedOwnerId == ownerId ? speechToText : null);

        public Task<ProviderConfig?> GetDefaultTextToSpeechAsync(
            Guid requestedOwnerId, CancellationToken cancellationToken) =>
            Task.FromResult(requestedOwnerId == ownerId ? textToSpeech : null);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => response(request);
    }
}
