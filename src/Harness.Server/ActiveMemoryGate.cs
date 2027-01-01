using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

/// <summary>
/// The text side of active memory (docs/memory.md#active-memory): the search query a user message yields, its content
/// words, the trivial-message rule and the full-text query. Deterministic and provider-free.
/// </summary>
internal static partial class ActiveMemoryText
{
    internal const int MaximumQueryLength = 1_000;
    private const int MaximumTsQueryTerms = 24;

    // Common English function words and conversational filler: they carry no topic.
    private static readonly FrozenSet<string> StopWords = """
        a about above after again against all am an and any are aren't as at be because been before being below between both
        but by can can't cannot could couldn't did didn't do does doesn't doing don't down during each few for from further
        had hadn't has hasn't have haven't having he he'd he'll he's her here here's hers herself him himself his how how's
        i i'd i'll i'm i've if in into is isn't it it's its itself let's me more most mustn't my myself no nor not of off on
        once only or other ought our ours ourselves out over own same shan't she she'd she'll she's should shouldn't so some
        such than that that's the their theirs them themselves then there there's these they they'd they'll they're they've
        this those through to too under until up very was wasn't we we'd we'll we're we've were weren't what what's when
        when's where where's which while who who's whom why why's will with won't would wouldn't you you'd you'll you're
        you've your yours yourself yourselves just also yes yeah yep ok okay oh hey hi hello please thanks thank tell know
        think want like get got go going gonna really right now well still even much many lot lots thing things something
        anything everything say said says make made could would should might may must need needs let us im ive dont doesnt
        didnt cant wont isnt arent wasnt werent its thats whats hes shes theyre youre were
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);

    // Whole messages that acknowledge rather than ask or tell (after lower-casing and dropping punctuation).
    private static readonly FrozenSet<string> Acknowledgements = new[]
    {
        "ok", "okay", "k", "kk", "thanks", "thank you", "thanks a lot", "thank you so much", "thx", "ty", "yes", "yeah", "yep",
        "yup", "no", "nope", "sure", "cool", "great", "nice", "awesome", "perfect", "got it", "sounds good", "lol", "haha",
        "hi", "hello", "hey", "bye", "goodbye", "good night", "good morning", "good evening", "see you", "ok thanks",
        "okay thanks", "ok thank you", "okay thank you", "alright", "all right", "right", "fine", "done", "agreed",
        "makes sense", "never mind", "nevermind", "continue", "go on", "go ahead", "please continue", "carry on", "yes please",
        "no thanks", "no thank you", "thanks again", "cheers", "np", "no problem", "understood", "noted", "good", "great thanks",
        "wow", "hmm", "ah", "oh", "oh ok", "oh okay", "i see", "ok cool", "okay cool", "will do", "sounds great", "love it",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The message as a search query: channel speaker prefixes, Harness headers and quoted reply context removed,
    /// whitespace collapsed, at most <see cref="MaximumQueryLength"/> characters.
    /// </summary>
    internal static string Query(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        // A channel turn that carries earlier unaddressed messages as context (ChannelAddressedTurns): the query is the
        // message addressed to the agent, never what other people said before it.
        if (message.LastIndexOf(ChannelAddressedTurns.Footer, StringComparison.Ordinal) is >= 0 and var footer)
            message = message[(footer + ChannelAddressedTurns.Footer.Length)..];
        var builder = new StringBuilder(Math.Min(message.Length, MaximumQueryLength + 64));
        foreach (var raw in message.Split('\n'))
        {
            var line = raw.Trim();
            // "[User steering follow-up]", "[Reply to a message from …]" and other bracketed headers, and their quotes.
            if (line.Length == 0 || HeaderLine().IsMatch(line) || line.StartsWith('>')) continue;
            line = SpeakerPrefix().Replace(line, "");
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(line);
            if (builder.Length >= MaximumQueryLength) break;
        }
        var query = WhiteSpace().Replace(builder.ToString(), " ").Trim();
        return TextBounds.Truncate(query, MaximumQueryLength);
    }

    /// <summary>Lower-case letter/digit words of at least two characters (any number), stop words removed, in order.</summary>
    internal static IReadOnlyList<string> ContentWords(string text)
    {
        var words = new List<string>();
        foreach (Match match in Word().Matches(text.ToLowerInvariant()))
        {
            var word = match.Value.Replace("’", "'", StringComparison.Ordinal);
            // "neo's" counts as "neo".
            if (word.EndsWith("'s", StringComparison.Ordinal)) word = word[..^2];
            word = word.Trim('\'');
            if (word.Length == 0 || StopWords.Contains(word)) continue;
            if (word.Length < 2 && !char.IsDigit(word[0])) continue;
            words.Add(word);
        }
        return words;
    }

    /// <summary>
    /// memory_search's lexical words: the content words, or, when the query has none (only stop words, such as a person
    /// named Will or May), every word as written, which <see cref="MemoryRecallSearch.Scope.LiteralWords"/> then matches.
    /// </summary>
    internal static (IReadOnlyList<string> Words, bool Literal) SearchWords(string query)
    {
        var words = ContentWords(query);
        if (words.Count > 0) return (words, false);
        var literal = new List<string>();
        foreach (Match match in Alphanumeric().Matches(query.ToLowerInvariant()))
            if (match.Value.Length >= 2 || char.IsDigit(match.Value[0])) literal.Add(match.Value);
        return (literal, literal.Count > 0);
    }

    /// <summary>Fewer than two content words, or a pure acknowledgement: no retrieval at all.</summary>
    internal static bool IsTrivial(string query)
    {
        var normalized = WhiteSpace().Replace(Punctuation().Replace(query.ToLowerInvariant(), " "), " ").Trim();
        return normalized.Length == 0 || Acknowledgements.Contains(normalized) || ContentWords(query).Count < 2;
    }

    /// <summary>
    /// An OR of the content words for PostgreSQL's English text search (to_tsquery). Words are letters and digits only,
    /// so no tsquery operator can appear. Empty when the message has no content word.
    /// </summary>
    internal static string TsQuery(IReadOnlyList<string> words)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in words)
            foreach (Match part in Alphanumeric().Matches(word))
                if (seen.Add(part.Value) && terms.Count < MaximumTsQueryTerms) terms.Add(part.Value);
        return string.Join(" | ", terms);
    }

    /// <summary>The share of <paramref name="words"/> that occur in <paramref name="corpus"/> (content words, distinct).</summary>
    internal static double Coverage(IReadOnlyList<string> words, IReadOnlySet<string> corpus)
    {
        var distinct = words.Distinct(StringComparer.Ordinal).ToArray();
        return distinct.Length == 0 ? 0 : distinct.Count(corpus.Contains) / (double)distinct.Length;
    }

    [GeneratedRegex(@"^\[[^\]\n]{1,160}\]:?$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderLine();

    // A multi-user channel's "[user: NAME]: " prefix at the start of a part.
    [GeneratedRegex(@"^\[user:[^\]\n]{0,200}\]:\s*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SpeakerPrefix();

    [GeneratedRegex(@"[\p{L}\p{N}]+(?:['’][\p{L}\p{N}]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Alphanumeric();

    [GeneratedRegex(@"[^\p{L}\p{N}\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex Punctuation();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}

/// <summary>One gate's thresholds (section 7). Scores are the reranker's when the profile has one, else cosine similarity.</summary>
internal sealed record ActiveMemoryGateThresholds(
    [property: JsonPropertyName("minScore")] double MinScore,
    [property: JsonPropertyName("minMargin")] double MinMargin,
    [property: JsonPropertyName("semanticBypass")] double SemanticBypass)
{
    internal bool IsValid => double.IsFinite(MinScore) && double.IsFinite(MinMargin) && double.IsFinite(SemanticBypass)
        && MinScore is >= -1 and <= 1 && MinMargin is >= 0 and <= 2 && SemanticBypass is >= -1 and <= MaximumBypass;

    // Above any cosine: the lexical anchor is never bypassed.
    internal const double MaximumBypass = 1.01;
}

/// <summary>Both gates of one profile: summarize on (recall-leaning) and summarize off (strict).</summary>
internal sealed record ActiveMemoryThresholds(
    [property: JsonPropertyName("strict")] ActiveMemoryGateThresholds Strict,
    [property: JsonPropertyName("summarize")] ActiveMemoryGateThresholds Summarize)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal bool IsValid => Strict is { IsValid: true } && Summarize is { IsValid: true };

    internal string ToJson() => JsonSerializer.Serialize(this, Json);

    internal static ActiveMemoryThresholds? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ActiveMemoryThresholds>(json, Json) is { IsValid: true } parsed ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The embedding/reranker profile thresholds belong to: the embedding model with its effective task formats, and the
/// reranker model or none. Changing either model (or the formats) selects other thresholds, never silently the old ones;
/// another usual name of the same model (<see cref="ModelName"/>) keeps them.
/// </summary>
internal static partial class ActiveMemoryProfile
{
    internal const string NoReranker = "none";

    // The two models with built-in thresholds, as servers and files usually call them. Only number formats whose scores stay
    // the same are named: at 4 bits they do not. A repository or path before the reranker's name counts for a GGUF file alone:
    // vLLM serves the published model under such a name, and what it answers then depends on a template nobody can see here.
    [GeneratedRegex(@"^(?:(?:.*[/\\])?(?<embedding>embeddinggemma-?2)|(?:.*[/\\](?=.*gguf))?qwen3-reranker(?:-0\.6b)?)(?:[-.:](?:gguf|latest|fp?16|bf16|fp?32|q8_0))*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownModel();

    /// <summary>The name thresholds are kept under: one for every usual spelling of a known model, else the configured name.</summary>
    internal static string ModelName(string configured) => KnownModel().Match(configured) is { Success: true } known
        ? known.Groups["embedding"].Success ? "embeddinggemma2" : "qwen3-reranker" : configured;

    /// <summary>A stored key under the names <see cref="ModelName"/> gives now; anything that is not a key stays as it is.</summary>
    internal static string UsualKey(string stored)
    {
        const string embedding = "embedding:", reranker = "|reranker:";
        var second = stored.LastIndexOf(reranker, StringComparison.Ordinal);
        var digest = second < 0 ? -1 : stored.LastIndexOf('#', second);
        return digest < embedding.Length || !stored.StartsWith(embedding, StringComparison.Ordinal) ? stored
            : embedding + ModelName(stored[embedding.Length..digest]) + stored[digest..second] + reranker + ModelName(stored[(second + reranker.Length)..]);
    }

    internal static string Key(ProviderConfig embedding, ProviderConfig? reranker)
    {
        var formats = EmbeddingTaskFormats.Query(embedding, "\u0001") + "\u0000" + EmbeddingTaskFormats.Document(embedding, "\u0002", "\u0001");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(formats)))[..12].ToLowerInvariant();
        return $"embedding:{ModelName(embedding.Model)}#{digest}|reranker:{(reranker is null ? NoReranker : ModelName(reranker.Model))}";
    }

    // The default formats' digest, so built-in calibrations name the profile they were measured on.
    internal static readonly string DefaultFormatsDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        EmbeddingTaskFormats.DefaultQueryFormat.Replace(EmbeddingTaskFormats.TextPlaceholder, "\u0001", StringComparison.Ordinal) + "\u0000"
        + EmbeddingTaskFormats.DefaultDocumentFormat.Replace(EmbeddingTaskFormats.TitlePlaceholder, "\u0002", StringComparison.Ordinal)
            .Replace(EmbeddingTaskFormats.TextPlaceholder, "\u0001", StringComparison.Ordinal))))[..12].ToLowerInvariant();

    /// <summary>
    /// Thresholds measured with the calibration harness on the
    /// deployed models with the default task formats. Any other profile has none until weekly calibration fits its own,
    /// and injects nothing meanwhile.
    /// </summary>
    internal static readonly FrozenDictionary<string, ActiveMemoryThresholds> Calibrated = new Dictionary<string, ActiveMemoryThresholds>
    {
        // Two-fold held-out precision 1.00 strict, 0.97 summarize.
        [$"embedding:embeddinggemma2#{DefaultFormatsDigest}|reranker:qwen3-reranker"] = new(
            Strict: new(0.05, 0, ActiveMemoryGateThresholds.MaximumBypass), Summarize: new(0.05, 0, ActiveMemoryGateThresholds.MaximumBypass)),
        // Strict fitted at the 0.98 target (held-out precision 0.97,
        // 1 of 70 unrelated messages fired); summarize held-out precision 0.73.
        [$"embedding:embeddinggemma2#{DefaultFormatsDigest}|reranker:{NoReranker}"] = new(
            Strict: new(0.66, 0.04, ActiveMemoryGateThresholds.MaximumBypass), Summarize: new(0.59, 0.06, 0.6)),
    }.ToFrozenDictionary(StringComparer.Ordinal);
}

/// <summary>A retrieved passage with every signal the gate and the note need.</summary>
internal sealed record ActiveMemoryCandidate(
    string Key,
    bool Wiki,
    Guid SourceId,
    string Title,
    string Header,
    string Content,
    DateTime Timestamp,
    double? Cosine,
    bool LexicalMatch,
    double Fused)
{
    internal double? Rerank { get; init; }
}

/// <summary>What the gate saw and decided, numbers only (logged and stored, never content).</summary>
internal sealed record ActiveMemoryGateResult(bool Passed, IReadOnlyList<ActiveMemoryCandidate> Selected, double TopScore,
    double Background, double Margin, bool Lexical, double? TopCosine, string Reason);

/// <summary>
/// The relevance gate (section 7). The top candidate's score (reranker when present, else cosine) must reach the
/// threshold and exceed the query's own background by the margin: the median cosine of its vector top 20 (a small index
/// counting its missing ranks as zero, unrelated), or, reranked,
/// the median of the reranked top <see cref="ActiveMemoryService.RerankDepth"/> (missing ranks counted as zero), and either share a content word with the query (a full-text match) or be semantically very
/// close (a paraphrase). The summarize gate passes up to four candidates that clear it; the strict gate passes one.
/// </summary>
internal static class ActiveMemoryGate
{
    internal const int BackgroundSize = 20;
    internal const int SummarizePassages = 4;

    internal static ActiveMemoryGateResult Evaluate(IReadOnlyList<ActiveMemoryCandidate> candidates, IReadOnlyList<double> vectorBackground,
        bool reranked, ActiveMemoryGateThresholds thresholds, bool summarize)
    {
        if (candidates.Count == 0) return new(false, [], 0, 0, 0, false, null, "no_candidates");
        double Score(ActiveMemoryCandidate candidate) => reranked ? candidate.Rerank ?? 0 : candidate.Cosine ?? -1;
        var ordered = candidates.OrderByDescending(Score).ThenByDescending(candidate => candidate.Fused)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal).ToArray();
        // The reranker scores only the top RerankDepth of the fused list; a missing one counts as irrelevant (zero).
        var background = reranked
            ? Median(ordered.Take(ActiveMemoryService.RerankDepth).Select(Score)
                .Concat(Enumerable.Repeat(0.0, Math.Max(0, ActiveMemoryService.RerankDepth - ordered.Length))))
            : Median(vectorBackground.Take(BackgroundSize).Concat(Enumerable.Repeat(0.0, Math.Max(0, BackgroundSize - vectorBackground.Count))));
        bool Clears(ActiveMemoryCandidate candidate) => Score(candidate) >= thresholds.MinScore
            && Score(candidate) - background >= thresholds.MinMargin
            && (candidate.LexicalMatch || (candidate.Cosine ?? -1) >= thresholds.SemanticBypass);
        var top = ordered[0];
        var topScore = Score(top);
        var selected = summarize ? ordered.Where(Clears).Take(SummarizePassages).ToArray()
            : Clears(top) ? [top] : [];
        var reason = selected.Length > 0 ? "passed"
            : topScore < thresholds.MinScore ? "score"
            : topScore - background < thresholds.MinMargin ? "margin"
            : "anchor";
        return new(selected.Length > 0, selected, topScore, background, topScore - background, top.LexicalMatch, top.Cosine, reason);
    }

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Where(double.IsFinite).Order().ToArray();
        if (sorted.Length == 0) return 0;
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>Scores as stored with a decision: rounded numbers only.</summary>
    internal static string ScoresJson(ActiveMemoryGateResult? gate, int candidates, bool reranked, string? summarizer = null) =>
        JsonSerializer.Serialize(new
        {
            candidates,
            reranked,
            top = gate is null ? (double?)null : Math.Round(gate.TopScore, 4),
            background = gate is null ? (double?)null : Math.Round(gate.Background, 4),
            margin = gate is null ? (double?)null : Math.Round(gate.Margin, 4),
            lexical = gate?.Lexical,
            cosine = gate?.TopCosine is { } cosine ? Math.Round(cosine, 4) : (double?)null,
            reason = gate?.Reason,
            summarizer
        });
}
