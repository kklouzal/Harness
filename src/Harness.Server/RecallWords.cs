using System.Text.RegularExpressions;

/// <summary>
/// The words of a memory_search query, read once for everything that goes by words: finding messages without embeddings,
/// the order of hits found by words, the part of a hit that is shown, and whether a waiting correction is about the query.
/// A term is a content word, which matches its other forms by its beginning, or a name as it was written: a file, path,
/// host, address or version (docker-compose.yml, 10.0.3), which full text search keeps as one word.
/// </summary>
internal sealed partial class RecallWords
{
    /// <summary>A longer query keeps its names, then its numbers, then its longest words: a hostile one costs no more.</summary>
    internal const int MaximumTerms = 12;
    private const int MaximumNameLength = 200;
    // The part of a cut text that the matching words may span; the rest is what stands around them.
    private const double MatchedShare = 0.75;

    internal enum Form { Name, Exact, Beginning }

    internal sealed record Term(string Text, Form Form)
    {
        /// <summary>What the word's other forms begin with (heating: heat, policies: polic). Only common English endings.</summary>
        internal string Root { get; } = Form == Form.Beginning ? Beginning(Text) : Text;

        /// <summary>This term as a word of a <see cref="MessageWordSearch"/>.</summary>
        internal string Search => Form switch
        {
            Form.Exact when char.IsLetter(Text[^1]) => MessageWordSearch.Either(Text, Text + "s"),
            Form.Exact => Text,
            _ => MessageWordSearch.Beginning(Root)
        };

        internal bool Matches(ReadOnlySpan<char> word) => Form == Form.Beginning
            // A short beginning also begins unrelated words: only a form about as long as the word itself counts.
            ? word.StartsWith(Root, StringComparison.Ordinal) && (Root.Length >= 6 || word.Length <= Text.Length + 3)
            : word.SequenceEqual(Text) || word.Length == Text.Length + 1 && word[^1] == 's' && char.IsLetter(Text[^1]) && word.StartsWith(Text, StringComparison.Ordinal);

        private static string Beginning(string word)
        {
            foreach (var (ending, kept) in Endings)
                if (word.Length - ending.Length >= kept && word.EndsWith(ending, StringComparison.Ordinal)) return word[..^ending.Length];
            return word;
        }

        private static readonly (string Ending, int Kept)[] Endings =
            [("ies", 3), ("ing", 4), ("ed", 4), ("es", 3), ("s", 3), ("y", 4), ("e", 4)];
    }

    /// <summary>Text cut around its matching words, and where in the content (UTF-16) the first of them stands.</summary>
    internal readonly record struct Part(string Text, int Position);

    private readonly record struct Match(int Start, int End, int Term);

    private readonly double[] _weights;

    private RecallWords(IReadOnlyList<Term> terms, double[] weights) => (Terms, _weights) = (terms, weights);

    internal IReadOnlyList<Term> Terms { get; }

    internal static RecallWords Parse(string query)
    {
        var terms = new List<Term>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Name(run);
            if (name is not null && seen.Add(name)) terms.Add(new(name, Form.Name));
            // The numbers of an address or a version say nothing on their own.
            if (name is not null && !name.Any(char.IsLetter)) continue;
            foreach (var word in ActiveMemoryText.ContentWords(run)) Add(word, exact: false);
        }
        // Only stop words, such as a person named Will: as written.
        if (terms.Count == 0)
            foreach (var word in ActiveMemoryText.SearchWords(query).Words) Add(word, exact: true);
        var kept = terms.Count <= MaximumTerms ? terms.ToArray()
            : terms.OrderBy(term => term.Form == Form.Name ? 0 : term.Text.Any(char.IsDigit) ? 1 : 2)
                .ThenByDescending(term => term.Text.Length).Take(MaximumTerms).ToArray();
        return new(kept, [.. kept.Select(_ => 1.0)]);

        void Add(string word, bool exact)
        {
            foreach (System.Text.RegularExpressions.Match part in Alphanumeric().Matches(word))
                if ((part.Length >= 2 || char.IsDigit(part.Value[0])) && part.Length <= MaximumNameLength && seen.Add(part.Value))
                    terms.Add(new(part.Value, exact || part.Length <= 3 || part.Value.Any(char.IsDigit) ? Form.Exact : Form.Beginning));
        }
    }

    /// <summary>The query's names as terms of an English to_tsquery, "" without any.</summary>
    internal string NamesQuery => string.Join(" | ", Terms.Where(term => term.Form == Form.Name)
        .Select(term => $"'{term.Text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal)}'"));

    /// <summary>The same words weighted by how rare each is: <paramref name="found"/> messages have it, counted up to <paramref name="most"/>.</summary>
    internal RecallWords Weighted(IReadOnlyList<int> found, int most) =>
        new(Terms, [.. found.Select(count => Math.Log(1 + most / Math.Max(count, 0.5)))]);

    /// <summary>The share of the query's words that <paramref name="text"/> has, by weight: 0 to 1.</summary>
    internal double Share(string text)
    {
        var total = _weights.Sum();
        return total == 0 ? 0 : Matches(text).Select(match => match.Term).Distinct().Sum(term => _weights[term]) / total;
    }

    /// <summary>The share of the query's words that <paramref name="text"/> has, each counted alike.</summary>
    internal double Found(string text) =>
        Terms.Count == 0 ? 0 : Matches(text).Select(match => match.Term).Distinct().Count() / (double)Terms.Count;

    /// <summary>
    /// At most <paramref name="maximum"/> characters of <paramref name="content"/>: all of it when it fits, else the part
    /// with the most of the query's words, a word that is rare in the content before one it repeats; its beginning when
    /// it has none of them. "…" marks where text was left out.
    /// </summary>
    internal Part Cut(string content, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 10);
        var text = content.TrimStart();
        var skipped = content.Length - text.Length;
        text = text.TrimEnd();
        var matches = Matches(text);
        var (start, end) = Closest(matches, (int)(maximum * MatchedShare));
        if (text.Length <= maximum) return new(text, skipped + start);
        // One character at each end for "…".
        var room = maximum - 2;
        var from = Math.Max(0, start - Math.Max(0, room - (end - start)) / 3);
        var to = Math.Min(text.Length, from + room);
        from = Math.Max(0, Math.Min(from, to - room));
        if (from > 0) from = Opening(text, from, start);
        if (to < text.Length) to = Closing(text, Math.Max(end, from + 1), to);
        return new((from > 0 ? "…" : "") + text[from..to].Trim() + (to < text.Length ? "…" : ""), skipped + start);
    }

    // The shortest stretch, at most span long, with the greatest weight of different words; the text's beginning without any.
    private (int Start, int End) Closest(IReadOnlyList<Match> matches, int span)
    {
        if (matches.Count == 0) return (0, 0);
        var times = new int[Terms.Count];
        foreach (var match in matches) times[match.Term]++;
        var inside = new int[Terms.Count];
        var (left, score, best) = (0, 0.0, 0.0);
        var closest = (matches[0].Start, matches[0].End);
        foreach (var match in matches)
        {
            if (inside[match.Term]++ == 0) score += Weight(match.Term);
            while (inside[matches[left].Term] > 1 || match.End - matches[left].Start > span && matches[left] != match)
            {
                if (--inside[matches[left].Term] == 0) score -= Weight(matches[left].Term);
                left++;
            }
            if (score <= best + 1e-9) continue;
            best = score;
            closest = (matches[left].Start, match.End);
        }
        return closest;

        double Weight(int term) => _weights[term] / (1 + Math.Log(times[term]));
    }

    private List<Match> Matches(string text)
    {
        // Invariant lower case maps each UTF-16 unit to one unit, so positions hold in the original.
        var lower = text.ToLowerInvariant();
        var matches = new List<Match>();
        foreach (var word in Alphanumeric().EnumerateMatches(lower))
            for (var term = 0; term < Terms.Count; term++)
                if (Terms[term].Form != Form.Name && Terms[term].Matches(lower.AsSpan(word.Index, word.Length)))
                {
                    matches.Add(new(word.Index, word.Index + word.Length, term));
                    break;
                }
        var words = matches.Count;
        for (var term = 0; term < Terms.Count; term++)
        {
            if (Terms[term].Form != Form.Name) continue;
            var name = Terms[term].Text;
            for (var at = lower.IndexOf(name, StringComparison.Ordinal); at >= 0; at = lower.IndexOf(name, at + name.Length, StringComparison.Ordinal))
                if ((at == 0 || !char.IsLetterOrDigit(lower[at - 1])) && (at + name.Length == lower.Length || !char.IsLetterOrDigit(lower[at + name.Length])))
                    matches.Add(new(at, at + name.Length, term));
        }
        if (matches.Count > words) matches.Sort((one, other) => one.Start != other.Start ? one.Start.CompareTo(other.Start) : one.End.CompareTo(other.End));
        return matches;
    }

    // A cut text begins at a line, else a sentence, else a word.
    private static int Opening(string text, int from, int latest)
    {
        var before = text.AsSpan(from, latest - from);
        var line = before.IndexOf('\n');
        if (line >= 0) return from + line + 1;
        for (var index = 0; index + 1 < before.Length; index++)
            if (before[index] is '.' or '!' or '?' && char.IsWhiteSpace(before[index + 1])) return from + index + 2;
        for (var index = 0; index < before.Length; index++)
            if (char.IsWhiteSpace(before[index])) return from + index + 1;
        return char.IsLowSurrogate(text[from]) ? from + 1 : from;
    }

    // It ends after a word.
    private static int Closing(string text, int earliest, int to)
    {
        for (var index = to; index > earliest; index--)
            if (char.IsWhiteSpace(text[index])) return index;
        return char.IsLowSurrogate(text[to]) && char.IsHighSurrogate(text[to - 1]) ? to - 1 : to;
    }

    // Several words joined by more than an apostrophe: docker-compose.yml, /etc/hosts, 192.0.2.18, sam@example.org.
    private static string? Name(string run)
    {
        var name = run.TrimStart('(', '[', '{', '"', '\'', '`', '“', '”', '‘', '«', '„', ',', '¿', '¡');
        var end = name.Length;
        while (end > 0 && !char.IsLetterOrDigit(name[end - 1])) end--;
        name = name[..end];
        // The parser of the text index drops markup and entities (ConversationMessageSearch.Search).
        if (name.Length is 0 or > MaximumNameLength || name.AsSpan().IndexOfAny('<', ';') >= 0) return null;
        var first = 0;
        while (!char.IsLetterOrDigit(name[first])) first++;
        for (var index = first; index < name.Length; index++)
            if (!char.IsLetterOrDigit(name[index]) && name[index] is not ('\'' or '’')) return name.ToLowerInvariant();
        return null;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Alphanumeric();
}
