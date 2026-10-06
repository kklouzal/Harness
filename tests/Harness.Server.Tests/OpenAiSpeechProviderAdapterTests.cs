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
        Assert.True(OpenAiSpeechToTextProviderAdapter.PluginDescriptor.Supports(
            ProviderPurpose.SpeechToText));
        Assert.False(OpenAiSpeechToTextProviderAdapter.PluginDescriptor.Supports(
            ProviderPurpose.TextToSpeech));
        Assert.True(OpenAiTextToSpeechProviderAdapter.PluginDescriptor.Supports(
            ProviderPurpose.TextToSpeech));
        Assert.False(OpenAiTextToSpeechProviderAdapter.PluginDescriptor.Supports(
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
    public async Task SynthesisUsesConfiguredVoiceAndStreamsWaveAudio()
    {
        var expected = new byte[] { 82, 73, 70, 70, 1, 2, 3, 4 };
        var handler = new StubHandler(async request =>
        {
            Assert.Equal("https://speech.invalid/root/v1/audio/speech",
                request.RequestUri!.AbsoluteUri);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync());
            Assert.Equal("speech-model", payload.RootElement.GetProperty("model").GetString());
            Assert.Equal("Speak clearly.", payload.RootElement.GetProperty("input").GetString());
            Assert.Equal("claudia", payload.RootElement.GetProperty("voice").GetString());
            Assert.Equal("wav", payload.RootElement.GetProperty("response_format").GetString());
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
                Content = new ByteArrayContent([1, 2, 3])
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
        Assert.Equal([1, 2, 3], output.ToArray());
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => service.TranscribeAsync(
            Guid.NewGuid(), new(new MemoryStream([1]), "audio/wav"), CancellationToken.None));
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

    private static ProviderConfig SpeechProvider(string type, string? defaultVoice = null)
    {
        var configuration = defaultVoice is null
            ? "{\"baseUrl\":\"https://speech.invalid/root/\"}"
            : JsonSerializer.Serialize(new
            {
                baseUrl = "https://speech.invalid/root/",
                defaultVoice
            });
        return new(
            Guid.NewGuid(), Guid.NewGuid(), "Speech", type,
            new Uri("https://speech.invalid/root/"), "speech-model",
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: configuration);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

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
