using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

/// <summary>
/// Pipecat Audience rc2.1 on the CPU (the reference runtime's <c>CachedCardsClassifier</c>): the encoder reads each
/// card's text once (kept in a bounded least-recently-used cache) and the line on every request, and the head scores
/// each person from the line, their card and their feature vector. Files: <c>encoder_fp16.onnx</c> and
/// <c>head_fp16.onnx</c> (16-bit weights, cast to 32-bit when they load: the same answers as full precision at half
/// the size), <c>tokenizer.json</c> and <c>config.json</c> (lengths and temperatures). Thread-safe; one session per
/// graph with <c>threads</c> intra-op threads.
/// </summary>
internal sealed class AudienceModel : IDisposable
{
    internal const string Release = "rc2.1";
    internal const int CardCacheCapacity = 64;
    internal static readonly string[] Files = ["encoder_fp16.onnx", "head_fp16.onnx", "tokenizer.json", "config.json"];

    private readonly InferenceSession _encoder;
    private readonly InferenceSession _head;
    private readonly AudienceTokenizer _tokenizer;
    private readonly int _cardLength;
    private readonly int _lineLength;
    private readonly (double Person, double Unclear, double Group) _temperatures;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Text, EncodedCard Card)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Text, EncodedCard Card)> _recency = new();

    private sealed record EncodedCard(float[] States, float[] Projected, int Length);

    private AudienceModel(InferenceSession encoder, InferenceSession head, AudienceTokenizer tokenizer, int cardLength, int lineLength,
        (double, double, double) temperatures)
    {
        (_encoder, _head, _tokenizer, _cardLength, _lineLength, _temperatures) = (encoder, head, tokenizer, cardLength, lineLength, temperatures);
    }

    /// <summary>Whether every model file is in <paramref name="directory"/>.</summary>
    internal static bool IsPresent(string directory) => Files.All(file => File.Exists(Path.Combine(directory, file)));

    internal static AudienceModel Load(string directory, int threads)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "config.json")));
        var root = config.RootElement;
        if (root.GetProperty("render_version").GetString() != AudienceFeatures.RenderVersion)
            throw new InvalidDataException($"The Audience model reads {root.GetProperty("render_version").GetString()}; Harness renders {AudienceFeatures.RenderVersion}.");
        var temperatures = root.GetProperty("temperatures");
        var tokenizer = AudienceTokenizer.Load(Path.Combine(directory, "tokenizer.json"));
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        var encoder = new InferenceSession(Path.Combine(directory, "encoder_fp16.onnx"), options);
        try
        {
            var head = new InferenceSession(Path.Combine(directory, "head_fp16.onnx"), options);
            return new(encoder, head, tokenizer, root.GetProperty("card_len").GetInt32(), root.GetProperty("line_len").GetInt32(),
                (temperatures.GetProperty("person").GetDouble(), temperatures.GetProperty("unclear").GetDouble(), temperatures.GetProperty("group").GetDouble()));
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    /// <summary>The tokenizer, for the parity tests.</summary>
    internal AudienceTokenizer Tokenizer => _tokenizer;

    internal int CardLength => _cardLength;

    internal int LineLength => _lineLength;

    /// <summary>The raw logits: one per person in request order, unclear and group.</summary>
    internal (float[] Person, float Unclear, float Group) Logits(AudienceRequest request)
    {
        var cards = request.Present.Select(card => Card(AudienceFeatures.CardText(card))).ToArray();
        var people = cards.Length;
        var longest = cards.Max(card => card.Length);
        const int Hidden = 384, Projection = 128;
        var g = new float[people * longest * Hidden];
        var gp = new float[people * longest * Projection];
        var cardMask = new long[people * longest];
        for (var index = 0; index < people; index++)
        {
            var card = cards[index];
            card.States.CopyTo(g, index * longest * Hidden);
            card.Projected.CopyTo(gp, index * longest * Projection);
            Array.Fill(cardMask, 1L, index * longest, card.Length);
        }
        var (text, currentLength) = AudienceFeatures.LineInput(request);
        var (ids, offsets) = _tokenizer.Encode(text, _lineLength);
        var current = offsets.Select(offset => offset.End > offset.Start && offset.End <= currentLength ? 1f : 0f).ToArray();
        var (h, hp, q) = EncodeLine(ids);
        var (person, line) = AudienceFeatures.Build(request);
        var personValues = new float[people * AudienceFeatures.PersonDimensions];
        Buffer.BlockCopy(person, 0, personValues, 0, personValues.Length * sizeof(float));
        var m = ids.Length;
        using var inputs = new DisposableList(
            OrtValue.CreateTensorValueFromMemory(q, [1, Hidden]),
            OrtValue.CreateTensorValueFromMemory(h, [1, m, Hidden]),
            OrtValue.CreateTensorValueFromMemory(hp, [1, m, Projection]),
            OrtValue.CreateTensorValueFromMemory(current, [1, m]),
            OrtValue.CreateTensorValueFromMemory(g, [people, longest, Hidden]),
            OrtValue.CreateTensorValueFromMemory(gp, [people, longest, Projection]),
            OrtValue.CreateTensorValueFromMemory(cardMask, [people, longest]),
            OrtValue.CreateTensorValueFromMemory(personValues, [people, AudienceFeatures.PersonDimensions]),
            OrtValue.CreateTensorValueFromMemory(line, [1, AudienceFeatures.LineDimensions]));
        using var runOptions = new RunOptions();
        using var outputs = _head.Run(runOptions, ["q", "h", "hp", "cur", "g", "gp", "card_mask", "pfeat", "lfeat"], inputs.Values,
            ["person", "unclear", "group"]);
        return (outputs[0].GetTensorDataAsSpan<float>().ToArray(), outputs[1].GetTensorDataAsSpan<float>()[0], outputs[2].GetTensorDataAsSpan<float>()[0]);
    }

    internal AudienceAnswer Answer(AudienceRequest request)
    {
        var (person, unclear, group) = Logits(request);
        return new([.. person.Select(logit => Sigmoid(logit / _temperatures.Person))],
            Sigmoid(unclear / _temperatures.Unclear), Sigmoid(group / _temperatures.Group));
    }

    // The reference's numerically stable logistic, on the logits as float32 widened to double.
    private static double Sigmoid(double x) => x >= 0 ? 1.0 / (1.0 + Math.Exp(-x)) : Math.Exp(x) / (1.0 + Math.Exp(x));

    private EncodedCard Card(string text)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(text, out var hit))
            {
                _recency.Remove(hit);
                _recency.AddFirst(hit);
                return hit.Value.Card;
            }
        }
        var (ids, _) = _tokenizer.Encode(text, _cardLength);
        var (states, projected, _) = EncodeLine(ids);
        var encoded = new EncodedCard(states, projected, ids.Length);
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(text, out var raced)) return raced.Value.Card;
            _cache[text] = _recency.AddFirst((text, encoded));
            while (_cache.Count > CardCacheCapacity)
            {
                _cache.Remove(_recency.Last!.Value.Text);
                _recency.RemoveLast();
            }
        }
        return encoded;
    }

    /// <summary>The number of card encodings kept.</summary>
    internal int CachedCards
    {
        get { lock (_cacheGate) return _cache.Count; }
    }

    // The encoder's token states, projected states and pooled state for one sequence.
    private (float[] States, float[] Projected, float[] Pooled) EncodeLine(long[] ids)
    {
        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        using var inputs = new DisposableList(
            OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]),
            OrtValue.CreateTensorValueFromMemory(mask, [1, ids.Length]));
        using var runOptions = new RunOptions();
        using var outputs = _encoder.Run(runOptions, ["ids", "mask"], inputs.Values, ["h", "hp", "pooled"]);
        return (outputs[0].GetTensorDataAsSpan<float>().ToArray(), outputs[1].GetTensorDataAsSpan<float>().ToArray(),
            outputs[2].GetTensorDataAsSpan<float>().ToArray());
    }

    private sealed class DisposableList(params OrtValue[] values) : IDisposable
    {
        internal IReadOnlyCollection<OrtValue> Values => values;

        public void Dispose()
        {
            foreach (var value in values) value.Dispose();
        }
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _head.Dispose();
    }
}
