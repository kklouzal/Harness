using System.Text.RegularExpressions;

/// <summary>
/// One skill as automatic selection weighs it: its current revision, the words of its parts, its learned aliases and its
/// procedure signature (docs/goals-and-skills.md "Selection and placement").
/// </summary>
internal sealed record SkillCandidate(StoredSkill Skill, IReadOnlyList<string> Aliases, SkillSignature? Signature)
{
    private SkillRelevance.Fields? _fields;
    internal SkillRelevance.Fields Words => _fields ??= SkillRelevance.FieldsOf(Skill.Document, Aliases);
}

/// <summary>
/// Deterministic task relevance with a floor. A skill is relevant to a task when the task names enough of what the
/// skill's title, "use when", summary and aliases say, weighted by how rare each word is in the owner's library: two
/// skills that share a word ("playwright") are told apart by the words only one of them has. No model or embedding call.
/// </summary>
internal static partial class SkillRelevance
{
    // Measured on the production replay (review/feature-audit-20261111/skills-delivery-r14.md): below this share of a
    // skill's weighted key words a task is unrelated to it, and at least two distinct key words must match.
    internal const double Floor = 0.12;
    internal const int MinimumTerms = 2;

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "that", "this", "with", "from", "into", "our", "you", "your", "are", "was", "were", "have", "has",
        "had", "will", "would", "could", "should", "please", "need", "want", "using", "use", "make", "create", "work", "task",
        "help", "file", "files", "report", "output", "input", "result", "results", "step", "steps", "check", "ensure",
        "properly", "can", "not", "but", "all", "any", "its", "it's", "when", "what", "which", "where", "how", "why", "who",
        "then", "than", "them", "they", "their", "there", "these", "those", "some", "such", "only", "also", "each", "every",
        "via", "per", "about", "after", "before", "over", "under", "more", "most", "other", "same", "very", "just", "like",
        "now", "new", "get", "got", "let", "lets", "one", "two", "out", "off", "too", "yes", "okay", "sure", "thanks", "thank",
        "here", "able", "being", "been", "does", "did", "doing", "done", "don't", "into", "onto", "upon", "while", "without",
        "within", "agent", "user", "skill", "skills", "need", "needs", "you're", "i'm", "it", "is", "be", "to", "of", "in", "on",
        "at", "as", "by", "an", "or", "if", "so", "up", "no", "ok", "do", "we", "us", "my", "me",
    };

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9]{2,39}", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    /// <summary>Lower-case words of three or more characters, split at underscores and punctuation, plurals folded.</summary>
    internal static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return words;
        foreach (Match match in WordPattern().Matches(text.Length > 8192 ? text[..8192] : text))
        {
            var word = Fold(match.Value.ToLowerInvariant());
            if (!Stop.Contains(word)) words.Add(word);
        }
        return words;
    }

    private static string Fold(string word) =>
        word.Length > 4 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word;

    /// <summary>A skill's words by part: key words (title, use when, summary, aliases) and body words (the rest).</summary>
    internal sealed record Fields(IReadOnlySet<string> Key, IReadOnlySet<string> Title, IReadOnlySet<string> Body);

    internal static Fields FieldsOf(SkillDocument document, IReadOnlyList<string> aliases)
    {
        var title = Words(document.Title);
        var key = new HashSet<string>(title, StringComparer.Ordinal);
        key.UnionWith(Words(document.UseWhen));
        key.UnionWith(Words(document.Summary));
        foreach (var alias in aliases) key.UnionWith(Words(alias));
        var body = Words(string.Join('\n', document.Requires.Concat(document.Procedure).Concat(document.Verify).Concat(document.Avoid)));
        body.ExceptWith(key);
        return new(key, title, body);
    }

    /// <summary>Document frequencies of key words over the library the candidates come from.</summary>
    internal sealed class Library
    {
        private readonly Dictionary<string, int> _frequency = new(StringComparer.Ordinal);
        internal int Count { get; }
        internal Library(IEnumerable<Fields> skills)
        {
            foreach (var fields in skills)
            {
                Count++;
                foreach (var word in fields.Key.Concat(fields.Body).Distinct(StringComparer.Ordinal))
                    _frequency[word] = _frequency.GetValueOrDefault(word) + 1;
            }
        }
        internal double Weight(string word) => Math.Log(1 + (Count + 1.0) / (_frequency.GetValueOrDefault(word) + 1.0));
    }

    /// <summary>The task's relevance to one skill: the weighted share of the skill's key words the task names (title words
    /// count double), and how many distinct key words matched.</summary>
    internal static (double Score, int Terms) Score(IReadOnlySet<string> task, Fields skill, Library library)
    {
        double total = 0, matched = 0;
        var terms = 0;
        foreach (var word in skill.Key)
        {
            var weight = library.Weight(word) * (skill.Title.Contains(word) ? 2 : 1);
            total += weight;
            if (task.Contains(word)) { matched += weight; terms++; }
        }
        // Body words support a key-word match but never make one on their own.
        if (terms > 0)
            foreach (var word in skill.Body)
                if (task.Contains(word)) matched += 0.25 * library.Weight(word);
        return total <= 0 ? (0, 0) : (Math.Min(1, matched / total), terms);
    }

    internal static bool Relevant((double Score, int Terms) relevance) => relevance.Score >= Floor && relevance.Terms >= MinimumTerms;

    /// <summary>The candidates above the floor, most relevant first (identity breaks ties), at most <paramref name="limit"/>.</summary>
    internal static IReadOnlyList<(SkillCandidate Candidate, double Score)> Select(string task, IReadOnlyList<SkillCandidate> candidates,
        int limit, Library? library = null)
    {
        library ??= new Library(candidates.Select(candidate => candidate.Words));
        var words = Words(task);
        return candidates.Select(candidate => (Candidate: candidate, Relevance: Score(words, candidate.Words, library)))
            .Where(item => Relevant(item.Relevance))
            .OrderByDescending(item => item.Relevance.Score).ThenBy(item => item.Candidate.Skill.Id)
            .Take(limit).Select(item => (item.Candidate, item.Relevance.Score)).ToArray();
    }

    /// <summary>
    /// Alias self-repair (hindsight "vocabulary" misses): the task's words a skill's key words lack, rarest in the library
    /// first, at most <paramref name="limit"/>. Only words that occur in the library at most once qualify, so an alias
    /// never adds a word that would make the skill match every task.
    /// </summary>
    internal static IReadOnlyList<string> AliasTerms(string task, Fields skill, Library library, int limit = 4) =>
        Words(task).Where(word => !skill.Key.Contains(word) && word.Length >= 4)
            .OrderByDescending(library.Weight).ThenBy(word => word, StringComparer.Ordinal)
            .Take(limit).ToArray();
}
