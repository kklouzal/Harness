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
    private const double MinPrimaryStrength = 0.10;
    private static readonly string[] OrdinalLevels = ["0", "1", "2", "3", "4"];
    private const string QuietAction = "quiet_action";
    private const double QuietOutputGain = 0.5;
    private const double QuietOutputSupportRatio = 1.5;

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly (string Name, bool Signed)[] Axes =
    [
        ("valence", true), ("arousal", true), ("projection", true), ("pace", true),
        ("chatty", true), ("lively", true), ("hesitant", true), ("happy", false),
        ("sad", false), ("calm", false), ("angry", false), ("scared", false), ("confused", false)
    ];
    private static readonly JsonElement CanonicalQuestions = LoadQuestions("VoiceExpressionQuestions.json");
    private readonly Uri? _endpoint = ReadEndpoint(configuration);
    private readonly DecisionPolicy _policy = ReadPolicy(configuration);
    private readonly TimeSpan _budget = ReadBudget(configuration);
    // Optional speech decisions never queue in the sender.
    private readonly SemaphoreSlim _slots = CreateSlots(configuration);

    internal bool Enabled => _endpoint is not null;

    internal async Task<VoiceSynthesisDecision?> SelectAsync(ChannelVoiceOutboxItem item, string speech,
        CancellationToken cancellationToken, VoiceSynthesisControls controls = VoiceSynthesisControls.Expression)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selectExpression = controls.HasFlag(VoiceSynthesisControls.Expression);
        var allowOutputGain = controls.HasFlag(VoiceSynthesisControls.OutputGain) && _policy.SupportsOutputGain;
        if (_endpoint is null || (!selectExpression && !allowOutputGain) || !_slots.Wait(0, cancellationToken)) return null;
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
            var selectGain = allowOutputGain && !string.IsNullOrWhiteSpace(context);
            if (!selectExpression && !selectGain) return null;
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            request.Content = JsonContent.Create(new
            {
                model = _policy.Model,
                state = new { speech, message_being_answered = context },
                questions = selectGain ? Jev2GainQuestions.Value : _policy.Questions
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
            try { return Parse(document.RootElement, _policy, selectExpression, selectGain); }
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

    private static VoiceSynthesisDecision? Parse(JsonElement response, DecisionPolicy policy, bool selectExpression, bool selectGain)
    {
        if (response.ValueKind != JsonValueKind.Object
            || (response.TryGetProperty("truncated", out var truncated) && truncated.ValueKind != JsonValueKind.False)
            || !response.TryGetProperty("answers", out var answers)
            || answers.ValueKind != JsonValueKind.Object) return null;

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        double? outputGain = null;
        foreach (var output in answers.EnumerateObject())
        {
            if (selectGain && output.NameEquals(QuietAction))
            {
                if (SelectsQuietOutput(output.Value) && HasStringValue(response, "model", Jev2.Model))
                    outputGain = QuietOutputGain;
                continue;
            }
            if (!policy.Questions.TryGetProperty(output.Name, out _) || output.Value.ValueKind != JsonValueKind.Object
                || !output.Value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != "score" || !output.Value.TryGetProperty("score", out var number)
                || number.ValueKind != JsonValueKind.Number || !number.TryGetDouble(out var value)
                || !double.IsFinite(value) || value is < 0 or > LastLevel
                || !scores.TryAdd(output.Name, value)) return null;
        }
        if (scores.Count != Axes.Length) return null;
        // A requested lower level is the complete adjustment. Combining gain with learned
        // projection changed both the speaker's timbre and the attenuation a second time.
        if (outputGain.HasValue) return new(null, outputGain);
        if (!selectExpression) return null;

        string? primary = null;
        double primaryMagnitude = MinPrimaryStrength;
        double primarySupport = 0;
        foreach (var (name, signed) in Axes)
        {
            var score = scores[name];
            var relative = score / LastLevel;
            var strength = policy.Calibration.Apply(name, signed ? 2 * relative - 1 : relative, signed);
            scores[name] = strength;
            if (!policy.SparseExpression) continue;

            var support = DirectionalSupport(answers.GetProperty(name), score, signed, strength);
            if (support is null) return null;
            var magnitude = Math.Abs(strength);
            if (support > 0.5 && magnitude > MinPrimaryStrength
                && (magnitude > primaryMagnitude || (magnitude == primaryMagnitude && support > primarySupport)))
            {
                primary = name;
                primaryMagnitude = magnitude;
                primarySupport = support.Value;
            }
        }
        if (policy.SparseExpression && primary is null) return null;

        double? Axis(string name) =>
            (!policy.SparseExpression || name == primary) && scores[name] != 0 ? scores[name] : null;

        var selectedExpression = new ProviderZonosExpression(
            Valence: Axis("valence"), Arousal: Axis("arousal"),
            Projection: Axis("projection"), Pace: Axis("pace"),
            Chatty: Axis("chatty"), Lively: Axis("lively"), Hesitant: Axis("hesitant"),
            Happy: Axis("happy"), Sad: Axis("sad"), Calm: Axis("calm"),
            Angry: Axis("angry"), Scared: Axis("scared"), Confused: Axis("confused"));
        return new(selectedExpression, null);
    }

    // Jev2's five ordinal bins describe the requested delivery. A confident neutral answer
    // must not authorize steering. Accept wire probabilities rounded to four decimal places.
    private static double? DirectionalSupport(JsonElement answer, double score, bool signed, double strength)
    {
        if (!answer.TryGetProperty("probabilities", out var probabilities) ||
            probabilities.ValueKind != JsonValueKind.Object || probabilities.EnumerateObject().Count() != OrdinalLevels.Length)
            return null;
        var neutral = signed ? 2 : 0;
        double total = 0, mean = 0, support = 0;
        for (var level = 0; level < OrdinalLevels.Length; level++)
        {
            if (!TryGetProbability(probabilities, OrdinalLevels[level], out var probability)) return null;
            total += probability;
            mean += level * probability;
            if ((strength > 0 && level > neutral) || (strength < 0 && level < neutral)) support += probability;
        }
        // Five rounded masses and a separately rounded expected level give absolute
        // error bounds 5 * .00005 and (1 + 2 + 3 + 4 + 1) * .00005 respectively.
        if (Math.Abs(total - 1) > 0.000250000001 || Math.Abs(mean - score) > 0.000550000001) return null;
        return support / total;
    }

    internal static bool SelectsQuietOutput(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object
            || !HasStringValue(answer, "type", "choice") || !HasStringValue(answer, "choice", "lower")
            || !answer.TryGetProperty("probabilities", out var probabilities) || probabilities.ValueKind != JsonValueKind.Object
            || probabilities.EnumerateObject().Count() != 2
            || !TryGetProbability(probabilities, "default", out var usual)
            || !TryGetProbability(probabilities, "lower", out var lower)) return false;

        return lower > usual && lower >= QuietOutputSupportRatio * usual && Math.Abs(lower + usual - 1) <= 0.000251;
    }

    private static bool HasStringValue(JsonElement parent, string name, string expected)
    {
        if (!parent.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        try { return property.GetString() == expected; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool TryGetProbability(JsonElement probabilities, string name, out double value)
    {
        value = 0;
        return probabilities.TryGetProperty(name, out var probability) && probability.ValueKind == JsonValueKind.Number
            && probability.TryGetDouble(out value) && value >= 0 && value <= 1;
    }

    private sealed record DecisionPolicy(string? Model, JsonElement Questions, VoiceExpressionCalibration Calibration,
        bool SparseExpression = false, bool SupportsOutputGain = false);

    private static DecisionPolicy ReadPolicy(IConfiguration configuration)
    {
        var model = configuration["Channels:VoiceExpression:Model"];
        switch (configuration["Channels:VoiceExpression:Variant"])
        {
            case null:
            case "canonical":
                return new(model, CanonicalQuestions,
                    new(configuration.GetSection("Channels:VoiceExpression:Calibration"), Axes));
            case "jev2":
                if (model is not null && model != Jev2.Model)
                    throw new InvalidOperationException($"Channels:VoiceExpression:Model must be {Jev2.Model} for the jev2 variant.");
                return Jev2.Policy;
            default:
                throw new InvalidOperationException("Channels:VoiceExpression:Variant must be canonical or jev2.");
        }
    }

    private static class Jev2
    {
        internal const string Model = "jev-style-2b-decision-v4";
        internal static readonly DecisionPolicy Policy = LoadPolicy();

        private static DecisionPolicy LoadPolicy()
        {
            using var settings = new ConfigurationManager();
            using var stream = OpenResource("VoiceExpressionJev2Calibration.json");
            settings.AddJsonStream(stream);
            return new(Model, LoadQuestions("VoiceExpressionJev2Questions.json"),
                new(settings, Axes), SparseExpression: true, SupportsOutputGain: true);
        }
    }

    private static class Jev2GainQuestions
    {
        internal static readonly JsonElement Value = Load();

        private static JsonElement Load()
        {
            using var stream = OpenResource("VoiceExpressionJev2QuietAction.json");
            using var action = JsonDocument.Parse(stream);
            var questions = Jev2.Policy.Questions.EnumerateObject().ToDictionary(
                question => question.Name, question => question.Value, StringComparer.Ordinal);
            questions.Add(QuietAction, action.RootElement);
            return JsonSerializer.SerializeToElement(questions);
        }
    }

    private static Stream OpenResource(string name) =>
        typeof(VoiceExpressionSelector).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Speech expression resource {name} is missing.");

    private static JsonElement LoadQuestions(string name)
    {
        using var stream = OpenResource(name);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != Axes.Length
            || !Axes.All(axis => root.TryGetProperty(axis.Name, out _)))
            throw new InvalidOperationException($"Speech expression resource {name} must contain the 13 supported controls.");
        return root.Clone();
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
