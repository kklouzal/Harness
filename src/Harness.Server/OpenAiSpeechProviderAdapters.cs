using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

internal sealed class OpenAiSpeechTransport(IHttpClientFactory httpClientFactory)
{
    internal const string HttpClientName = "openai.speech";
    internal static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// One <c>GET v1/models</c> with the provider's credential. The OpenAI speech API has no health route and many
    /// speech servers have no model list, so an HTTP answer counts as reachable (404 included) except 401 and 403, which
    /// say the credential is wrong, and 5xx, which is a server responding with an error (what provider calls count as
    /// down). The model and, for speech, the voice are checked only by the first real request.
    /// <see cref="ProviderHealthStatus.Detail"/> is fixed wording and the HTTP status only.
    /// </summary>
    internal async Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var limit = provider.RequestTimeout < HealthTimeout ? provider.RequestTimeout : HealthTimeout;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            using var request = ProviderHttp.Request(provider, HttpMethod.Get, new Uri(provider.RequireBaseUrl(), "v1/models"));
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                ? new(ProviderHealthState.Unavailable,
                    $"The server answered GET /v1/models with HTTP {(int)response.StatusCode}. It requires authentication: " +
                    $"check the provider's credential in {GenerationProviderFailures.Settings}.")
                : (int)response.StatusCode >= 500
                    ? new(ProviderHealthState.Unavailable,
                        $"The server answered GET /v1/models with HTTP {(int)response.StatusCode}: it is responding with an error. " +
                        "It may be starting or overloaded; check the server.")
                    : new(ProviderHealthState.Reachable);
        }
        catch (ProviderCredentialUnavailableException unusable)
        {
            return ProviderStatusProbe.CredentialUnreadable(unusable);
        }
        catch (HttpRequestException unreached)
        {
            return ProviderStatusProbe.Unreached(unreached);
        }
        catch (Exception exception) when (
            exception is TimeoutException or IOException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return ProviderStatusProbe.Unanswered("GET /v1/models", limit);
        }
    }

    internal async Task<ProviderSpeechToTextResult> TranscribeAsync(
        ProviderConfig provider,
        ProviderSpeechToTextRequest input,
        CancellationToken cancellationToken)
    {
        ProviderSpeechContract.Validate(input);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = ProviderHttp.Request(provider, HttpMethod.Post, new Uri(provider.RequireBaseUrl(), "v1/audio/transcriptions"));
        using var form = new MultipartFormDataContent();
        var bounded = new BoundedReadStream(
            input.Audio,
            ProviderSpeechContract.MaxAudioBytes,
            () => new InvalidOperationException(
                "Speech-to-text audio exceeded the 25 MiB limit."),
            leaveOpen: true);
        var audio = new StreamContent(bounded);
        audio.Headers.ContentType = MediaTypeHeaderValue.Parse(input.MediaType);
        form.Add(audio, "file", input.FileName);
        form.Add(new StringContent(provider.Model), "model");
        form.Add(new StringContent("json"), "response_format");
        if (input.Language is not null)
            form.Add(new StringContent(input.Language), "language");
        request.Content = form;

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new ProviderUnavailableException(
                $"Speech-to-text provider returned HTTP {(int)response.StatusCode} ({response.StatusCode})."
                + GenerationProviderFailures.StatusHint(response.StatusCode));
        if (response.Content.Headers.ContentLength > ProviderSpeechContract.MaxTranscriptionBytes)
            throw new ProviderProtocolException(
                "Speech-to-text provider response exceeded the 64 KiB limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await ReadBoundedJsonAsync(stream, timeout.Token);
        return ParseTranscription(document.RootElement);
    }

    internal async Task<ProviderSpeechAudio> SynthesizeAsync(
        ProviderConfig provider,
        ProviderTextToSpeechRequest input,
        string defaultVoice,
        Stream destination,
        CancellationToken cancellationToken)
    {
        ProviderSpeechContract.Validate(input);
        if (!destination.CanWrite)
            throw new ArgumentException("Text-to-speech destination must be writable.", nameof(destination));
        var voice = input.Voice ?? defaultVoice;
        if (!ProviderResultContract.ValidText(voice, ProviderSpeechContract.MaxVoiceLength))
            throw new InvalidOperationException(
                "Text-to-speech provider does not configure a valid default voice.");
        var text = input.Text;
        var configuration = provider.Configuration;
        if (configuration.TryGetProperty("removeAsterisks", out var removeAsterisks)
            && removeAsterisks.ValueKind == JsonValueKind.True)
        {
            text = text.Replace("*", "", StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("Text-to-speech input contains no text after removing asterisks.", nameof(input));
        }
        var expression = input.Expression is { HasValues: true } supplied
            && OpenAiSpeechProviderConfiguration.ZonosExpressionEnabled(provider, configuration) ? supplied : null;
        var outputGain = input.OutputGain is { } gain && gain != 1
            && OpenAiSpeechProviderConfiguration.ZonosOutputGainEnabled(provider, configuration) ? input.OutputGain : null;
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = provider.Model,
            input = text,
            voice,
            response_format = "wav",
            context_id = input.ContextId,
            expression,
            output_gain = outputGain,
        }, RequestJsonOptions);
        if (requestBytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
            throw new InvalidOperationException("Text-to-speech request exceeded the 4 MiB limit.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = OpenAiCompatibleRequestBuilder.JsonPost(
            provider, "v1/audio/speech", requestBytes);
        if (expression is not null || outputGain.HasValue) request.Options.Set(ProviderHttp.SameOriginOnlyOption, true);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new ProviderUnavailableException(
                $"Text-to-speech provider returned HTTP {(int)response.StatusCode} ({response.StatusCode})."
                + GenerationProviderFailures.StatusHint(response.StatusCode));
        if (response.Content.Headers.ContentLength > ProviderSpeechContract.MaxAudioBytes)
            throw new ProviderProtocolException(
                "Text-to-speech provider response exceeded the 25 MiB limit.");

        var declaredMediaType = response.Content.Headers.ContentType?.MediaType;
        if (declaredMediaType?.ToLowerInvariant() is not
            (null or "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave" or "application/octet-stream"))
            throw new ProviderProtocolException(
                "Text-to-speech provider did not return the requested WAV audio format.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[16 * 1024];
        var wave = new WaveAudioValidation();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            if (read == 0) break;
            wave.Consume(buffer.AsSpan(0, read));
            await destination.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }
        wave.Complete();
        return new ProviderSpeechAudio("audio/wav", OutputGainAcknowledged: outputGain is { } requestedGain
            ? AcknowledgesOutputGain(response.Headers, requestedGain) : null);
    }

    private static bool AcknowledgesOutputGain(HttpResponseHeaders headers, double requested)
    {
        if (!headers.TryGetValues("X-Output-Gain", out var values)) return false;
        using var entries = values.GetEnumerator();
        return entries.MoveNext()
            && double.TryParse(entries.Current, NumberStyles.Float, CultureInfo.InvariantCulture, out var acknowledged)
            && acknowledged == requested && !entries.MoveNext();
    }

    private static Task<JsonDocument> ReadBoundedJsonAsync(
        Stream stream,
        CancellationToken cancellationToken) =>
        ProviderHttp.ReadBoundedJsonAsync(stream, ProviderSpeechContract.MaxTranscriptionBytes,
            static () => new ProviderProtocolException("Speech-to-text provider response exceeded the 64 KiB limit."),
            "Speech-to-text provider returned invalid JSON.", new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            }, cancellationToken);

    internal static ProviderSpeechToTextResult ParseTranscription(JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw new ProviderProtocolException(
                    "Speech-to-text provider returned an invalid transcription response.");
            JsonElement textValue = default;
            string? language = null;
            var seenText = false;
            var seenLanguage = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == "text")
                {
                    if (seenText || property.Value.ValueKind != JsonValueKind.String)
                        throw new ProviderProtocolException("Speech-to-text provider returned an invalid transcription response.");
                    seenText = true;
                    textValue = property.Value;
                }
                else if (property.Name == "language")
                {
                    if (seenLanguage || property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        throw new ProviderProtocolException("Speech-to-text provider returned invalid language metadata.");
                    seenLanguage = true;
                    language = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetString();
                }
            }
            if (!seenText)
                throw new ProviderProtocolException("Speech-to-text provider returned an invalid transcription response.");
            return ProviderSpeechContract.Validate(new ProviderSpeechToTextResult(
                textValue.GetString()?.Trim() ?? string.Empty,
                string.IsNullOrWhiteSpace(language) ? null : language.Trim()));
        }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            // JSON can defer invalid-surrogate failure until GetString. Classify
            // malformed provider text here, not as an unrelated runtime fault.
            throw new ProviderProtocolException(
                "Speech-to-text provider returned invalid transcription text.", exception);
        }
    }
}

internal static class OpenAiSpeechProviderConfiguration
{
    internal const string ZonosExpressionKey = "zonosExpression";
    internal const string ZonosOutputGainKey = "zonosOutputGain";

    internal static readonly ProviderConfigurationFieldDescriptor BaseUrl = new(
        "baseUrl", "Base URL", ProviderConfigurationFieldType.HttpUrl,
        Required: true,
        HelpText: "The OpenAI-compatible server's address without /v1 (Harness appends /v1/audio/transcriptions or " +
                  "/v1/audio/speech), for example http://speech-host:8000/. No credentials, query or fragment.",
        MaximumLength: ProviderConfig.MaxBaseUrlLength,
        Projection: ProviderConfigurationProjection.BaseUrl);

    internal static string DefaultVoice(ProviderConfig provider)
    {
        var configuration = provider.Configuration;
        return configuration.TryGetProperty("defaultVoice", out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    internal static bool ZonosExpressionEnabled(ProviderConfig provider, JsonElement? configuration = null) =>
        provider.Type == ProviderTypes.OpenAiTextToSpeech
        && (configuration ?? provider.Configuration).TryGetProperty(ZonosExpressionKey, out var value)
        && value.ValueKind == JsonValueKind.True;

    internal static bool ZonosOutputGainEnabled(ProviderConfig provider, JsonElement? configuration = null) =>
        provider.Type == ProviderTypes.OpenAiTextToSpeech
        && (configuration ?? provider.Configuration).TryGetProperty(ZonosOutputGainKey, out var value)
        && value.ValueKind == JsonValueKind.True;
}

internal sealed class OpenAiSpeechToTextProviderAdapter(
    OpenAiSpeechTransport transport) : IProviderPlugin,
    IProviderSpeechToTextCapability, IProviderHealthCapability
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.OpenAiSpeechToText,
        "OpenAI-compatible speech to text",
        ProviderCapabilities.SpeechToText | ProviderCapabilities.Health,
        [OpenAiSpeechProviderConfiguration.BaseUrl]);

    public ProviderPluginDescriptor Descriptor => PluginDescriptor;

    public async Task<ProviderSpeechToTextResult> TranscribeAsync(
        ProviderConfig provider,
        ProviderSpeechToTextRequest request,
        CancellationToken cancellationToken) =>
        await GenerationProviderFailures.InvokeAsync(
            () => transport.TranscribeAsync(provider, request, cancellationToken), provider, FailureWording, cancellationToken);

    public Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        transport.GetHealthAsync(provider, cancellationToken);

    private static readonly GenerationFailureWording FailureWording = new("Speech-to-text provider", "nothing was transcribed",
        static provider => $"Speech-to-text provider did not answer within its {GenerationProviderFailures.Seconds(provider)} s request timeout; nothing was transcribed.",
        "Speech-to-text provider is unavailable.");
}

internal sealed class OpenAiTextToSpeechProviderAdapter(
    OpenAiSpeechTransport transport) : IProviderPlugin,
    IProviderTextToSpeechCapability, IProviderHealthCapability
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.OpenAiTextToSpeech,
        "OpenAI-compatible text to speech",
        ProviderCapabilities.TextToSpeech | ProviderCapabilities.Health,
        [
            OpenAiSpeechProviderConfiguration.BaseUrl,
            new(
                "defaultVoice", "Default voice", ProviderConfigurationFieldType.String,
                Required: true,
                HelpText: "Voice identifier sent when a request does not select one explicitly.",
                MaximumLength: ProviderSpeechContract.MaxVoiceLength),
            new(
                "removeAsterisks", "Remove asterisks from speech text", ProviderConfigurationFieldType.Boolean,
                HelpText: "Remove only ASCII * characters from outgoing speech, for providers that read them aloud. " +
                          "Preserve all other characters and the original message. Disabled by default."),
            new(
                OpenAiSpeechProviderConfiguration.ZonosExpressionKey, "Zonos speech expression", ProviderConfigurationFieldType.Boolean,
                HelpText: "Allow Harness to send optional speech expression strengths to a Zonos-compatible endpoint. Disabled by default."),
            new(
                OpenAiSpeechProviderConfiguration.ZonosOutputGainKey, "Zonos quiet output gain", ProviderConfigurationFieldType.Boolean,
                HelpText: "Allow Jev2 to lower the level of explicit quiet replies on a Zonos endpoint that supports output_gain. Disabled by default.")
        ]);

    public ProviderPluginDescriptor Descriptor => PluginDescriptor;

    public async Task<ProviderSpeechAudio> SynthesizeAsync(
        ProviderConfig provider,
        ProviderTextToSpeechRequest request,
        Stream destination,
        CancellationToken cancellationToken) =>
        await GenerationProviderFailures.InvokeAsync(
            () => transport.SynthesizeAsync(
                provider, request, OpenAiSpeechProviderConfiguration.DefaultVoice(provider),
                destination, cancellationToken),
            provider, FailureWording, cancellationToken);

    public Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        transport.GetHealthAsync(provider, cancellationToken);

    private static readonly GenerationFailureWording FailureWording = new("Text-to-speech provider", "no speech was synthesized",
        static provider => $"Text-to-speech provider did not answer within its {GenerationProviderFailures.Seconds(provider)} s request timeout; no speech was synthesized.",
        "Text-to-speech provider is unavailable.");
}
