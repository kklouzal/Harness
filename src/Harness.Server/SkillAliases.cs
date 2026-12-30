using System.Text.RegularExpressions;

/// <summary>
/// A skill automatic selection may deliver, without its text: what its procedure signature (null until the maintenance pass
/// derives it) needs to be matched with a run's calls.
/// </summary>
internal sealed record SkillCandidate(Guid Id, int Revision, SkillSignature? Signature, bool Learned);

/// <summary>
/// Alias self-repair for vocabulary misses (docs/skills.md "Missed opportunities"): when a skill's procedure
/// was performed for a task whose words lexical retrieval did not connect to it, the task's distinctive words become
/// aliases that retrieval searches with the skill's own text.
/// </summary>
internal static partial class SkillAliases
{
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "that", "this", "with", "from", "into", "our", "you", "your", "are", "was", "were", "have", "has",
        "had", "will", "would", "could", "should", "please", "need", "want", "using", "use", "make", "create", "work", "task",
        "help", "file", "files", "report", "output", "input", "result", "results", "step", "steps", "check", "ensure",
        "properly", "can", "not", "but", "all", "any", "its", "when", "what", "which", "where", "how", "why", "who", "then",
        "than", "them", "they", "their", "there", "these", "those", "some", "such", "only", "also", "each", "every", "via",
        "per", "about", "after", "before", "over", "under", "more", "most", "other", "same", "very", "just", "like", "now",
        "new", "get", "got", "let", "lets", "one", "two", "out", "off", "too", "yes", "okay", "sure", "thanks", "thank", "here",
        "able", "being", "been", "does", "did", "doing", "done", "dont", "onto", "upon", "while", "without", "within", "agent",
        "user", "skill", "skills", "needs", "youre", "again", "still", "really", "maybe", "think", "know", "look", "good",
    };

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9]{2,39}", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    /// <summary>Lower-case words of 4 to 40 letters and digits, split at underscores and punctuation.</summary>
    internal static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return words;
        foreach (Match match in WordPattern().Matches(text.Length > 8192 ? text[..8192] : text))
        {
            var word = match.Value.ToLowerInvariant();
            if (word.Length >= 4 && !Stop.Contains(word)) words.Add(word);
        }
        return words;
    }

    /// <summary>
    /// The task's words the skill's text and aliases lack, rarest across the given library texts first, at most
    /// <paramref name="limit"/>; a word that appears in more than a quarter of the library says nothing about this skill.
    /// </summary>
    internal static IReadOnlyList<string> Terms(string task, SkillDocument skill, IReadOnlyList<string> aliases,
        IReadOnlyList<HashSet<string>> library, int limit = 4)
    {
        var own = Words(SkillProcedure.DocumentText(skill));
        own.UnionWith(aliases);
        int Frequency(string word) => library.Count(words => words.Contains(word));
        var common = Math.Max(1, library.Count / 4);
        return Words(task).Where(word => !own.Contains(word)).Select(word => (word, frequency: Frequency(word)))
            .Where(item => item.frequency <= common).OrderBy(item => item.frequency).ThenBy(item => item.word, StringComparer.Ordinal)
            .Take(limit).Select(item => item.word).ToArray();
    }
}
