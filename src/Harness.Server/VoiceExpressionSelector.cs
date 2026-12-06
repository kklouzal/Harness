using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

internal sealed class VoiceExpressionSelector(
    IConfiguration configuration, IHttpClientFactory clients, ChannelVoiceOutboxStore store)
{
    internal const string HttpClientName = "VoiceExpression";
    internal const int MaximumContextCharacters = 600;
    private const int MaximumResponseBytes = 64 * 1024;
    private const int LastLevel = 4;

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonElement Questions = LoadQuestions();
    private static readonly (string Name, bool Signed)[] Axes =
    [
        ("valence", true), ("arousal", true), ("projection", true), ("pace", true),
        ("chatty", true), ("lively", true), ("hesitant", true), ("happy", false),
        ("sad", false), ("calm", false), ("angry", false), ("scared", false), ("confused", false)
    ];
    private readonly Uri? _endpoint = ReadEndpoint(configuration);
    private readonly string? _model = configuration["Channels:VoiceExpression:Model"];
    private readonly TimeSpan _budget = ReadBudget(configuration);
    private readonly VoiceExpressionCalibration _calibration = new(
        configuration.GetSection("Channels:VoiceExpression:Calibration"), Axes);
    // Optional speech decisions never queue in the sender.
    private readonly SemaphoreSlim _slots = CreateSlots(configuration);

    internal bool Enabled => _endpoint is not null;

    internal async Task<ProviderZonosExpression?> SelectAsync(ChannelVoiceOutboxItem item, string speech,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_endpoint is null || !_slots.Wait(0, cancellationToken)) return null;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(_budget);
        try
        {
            string? context = null;
            if (item.SourceRunId is not null)
            {
                var source = await store.ReadExpressionContextAsync(item, bounded.Token);
                if (!source.Current) return null;
                context = source.Text;
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            request.Content = JsonContent.Create(new
            {
                model = _model,
                state = new { speech, message_being_answered = context },
                questions = Questions
            }, options: RequestJson);
            // This opt-in speech decision route has no reason to forward text across an HTTP redirect.
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumResponseBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token);
            using var document = await ProviderHttp.ReadBoundedJsonAsync(stream, MaximumResponseBytes,
                static () => new ProviderProtocolException("Speech expression response exceeded its size limit."),
                "Speech expression response was not valid JSON.", new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }, bounded.Token);
            bounded.Token.ThrowIfCancellationRequested();
            try { return Parse(document.RootElement, _calibration); }
            catch (InvalidOperationException)
            {
                // A JSON string can contain malformed escaped Unicode rejected on access.
                return null;
            }
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Preserve the voice profile when the optional decision misses the speech deadline.
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or NpgsqlException
            or ProviderProtocolException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            _slots.Release();
        }
    }

    internal static ProviderZonosExpression? Parse(JsonElement response, VoiceExpressionCalibration? calibration = null)
    {
        if (response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("answers", out var answers)
            || answers.ValueKind != JsonValueKind.Object) return null;

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var output in answers.EnumerateObject())
        {
            if (!Questions.TryGetProperty(output.Name, out _) || output.Value.ValueKind != JsonValueKind.Object
                || !output.Value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != "score" || !output.Value.TryGetProperty("score", out var number)
                || number.ValueKind != JsonValueKind.Number || !number.TryGetDouble(out var value)
                || !double.IsFinite(value) || value is < 0 or > LastLevel
                || !scores.TryAdd(output.Name, value)) return null;
        }
        if (scores.Count != Questions.EnumerateObject().Count()) return null;

        double? Axis(string name, bool signed = false)
        {
            // The expected ordinal level is continuous. An exact baseline leaves the saved voice field alone.
            var value = scores[name] / LastLevel;
            var expression = signed ? 2 * value - 1 : value;
            if (calibration is not null) expression = calibration.Apply(name, expression, signed);
            return expression == 0 ? null : expression;
        }

        return new ProviderZonosExpression(
            Valence: Axis("valence", true), Arousal: Axis("arousal", true),
            Projection: Axis("projection", true), Pace: Axis("pace", true),
            Chatty: Axis("chatty", true), Lively: Axis("lively", true), Hesitant: Axis("hesitant", true),
            Happy: Axis("happy"), Sad: Axis("sad"), Calm: Axis("calm"),
            Angry: Axis("angry"), Scared: Axis("scared"), Confused: Axis("confused"));
    }

    private static JsonElement LoadQuestions()
    {
        using var stream = typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream("VoiceExpressionQuestions.json")
            ?? throw new InvalidOperationException("Speech expression questions are missing.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    private static Uri? ReadEndpoint(IConfiguration configuration)
    {
        var value = configuration["Channels:VoiceExpression:Endpoint"];
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")
            || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.Query.Length != 0)
            throw new InvalidOperationException("Channels:VoiceExpression:Endpoint must be an HTTP(S) URL without credentials, a query or a fragment.");
        return endpoint;
    }

    private static SemaphoreSlim CreateSlots(IConfiguration configuration)
    {
        var value = configuration["Channels:VoiceExpression:MaxConcurrentDecisions"];
        if (value is null) return new(1, 1);
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var slots)
            || slots is < 1 or > 2)
            throw new InvalidOperationException("Channels:VoiceExpression:MaxConcurrentDecisions must be 1 or 2.");
        return new(slots, slots);
    }

    private static TimeSpan ReadBudget(IConfiguration configuration)
    {
        var value = configuration["Channels:VoiceExpression:DeadlineMilliseconds"];
        if (value is null) return TimeSpan.FromSeconds(1);
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var milliseconds)
            || milliseconds is <= 0 or > 1_000)
            throw new InvalidOperationException("Channels:VoiceExpression:DeadlineMilliseconds must be between 1 and 1000.");
        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
