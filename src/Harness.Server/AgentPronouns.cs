using System.Text;

/// <summary>
/// An agent's pronouns (<c>agents.pronouns</c>, schema 40; docs/api.md "Agents"): at most <see cref="MaximumCount"/>
/// words, each 1 to <see cref="MaximumLength"/> letters (apostrophes and hyphens allowed), distinct ignoring case, in
/// the owner's order. The Audience threshold reads them to tell a voice line that speaks of the agent in the third
/// person (<see cref="ThirdPersonWords"/>); an agent without pronouns has no such gate.
/// </summary>
internal static class AgentPronouns
{
    internal const int MaximumCount = 3;
    internal const int MaximumLength = 20;

    // The database enforces what it can without the Unicode letter classes (which follow its locale): the count, no
    // NULL, and each entry 1 to 20 characters with no ASCII character other than letters, apostrophe and hyphen (so no
    // space, comma, digit or control). Letters beyond ASCII, case-insensitive uniqueness and NFC are the API's
    // (Normalize). The entries are joined with commas, so an entry with a comma would split: the pieces must be the entries.
    internal const string SchemaSql = """
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS pronouns text[] NOT NULL DEFAULT '{}';
        DO $agent_pronouns$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='agents'::regclass AND conname='agents_pronouns_check') THEN
                ALTER TABLE agents ADD CONSTRAINT agents_pronouns_check CHECK (
                    cardinality(pronouns) <= 3 AND array_position(pronouns, NULL) IS NULL
                    AND cardinality(string_to_array(array_to_string(pronouns, ','), ',')) = cardinality(pronouns)
                    AND array_to_string(pronouns, ',')
                        ~ '^([^\x01-\x26\x28-\x2c\x2e-\x40\x5b-\x60\x7b-\x7f]{1,20}(,[^\x01-\x26\x28-\x2c\x2e-\x40\x5b-\x60\x7b-\x7f]{1,20}){0,2})?$');
            END IF;
        END $agent_pronouns$;
        """;

    internal static readonly string Error =
        $"Pronouns must be a list of at most {MaximumCount} different words, each 1 to {MaximumLength} letters (apostrophes and hyphens allowed).";

    /// <summary>
    /// The stored form of requested pronouns (each trimmed and NFC-normalized, order kept), or null when any entry is
    /// invalid (<see cref="Error"/>).
    /// </summary>
    internal static string[]? Normalize(IReadOnlyList<string?> requested)
    {
        if (requested.Count > MaximumCount) return null;
        var pronouns = new string[requested.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < requested.Count; index++)
        {
            // Malformed UTF-16 cannot be normalized; a long entry is refused before any work (spaces around it included).
            if (requested[index] is not { } raw || raw.Length > 256 || !TextBounds.IsPersistable(raw)) return null;
            var pronoun = raw.Trim().Normalize();
            var (length, letter) = (0, false);
            foreach (var rune in pronoun.EnumerateRunes())
            {
                length++;
                if (Rune.IsLetter(rune)) letter = true;
                else if (rune.Value is not ('\'' or '’' or '-')) return null;
            }
            if (!letter || length > MaximumLength || !seen.Add(pronoun.ToLowerInvariant())) return null;
            pronouns[index] = pronoun;
        }
        return pronouns;
    }

    /// <summary>
    /// The words that speak of the agent in the third person: its pronouns and each one's reflexive (her: herself, him:
    /// himself, it: itself, them: themselves and themself, one: oneself), lowercase, distinct. None without pronouns.
    /// </summary>
    internal static IReadOnlyList<string> ThirdPersonWords(IReadOnlyList<string> pronouns)
    {
        var words = new List<string>(pronouns.Count * 2);
        foreach (var pronoun in pronouns)
        {
            var word = pronoun.ToLowerInvariant();
            if (!words.Contains(word)) words.Add(word);
            string[] reflexives = word switch
            {
                "her" => ["herself"],
                "him" => ["himself"],
                "it" => ["itself"],
                "them" => ["themselves", "themself"],
                "one" => ["oneself"],
                _ => [],
            };
            foreach (var reflexive in reflexives)
                if (!words.Contains(reflexive)) words.Add(reflexive);
        }
        return words;
    }

    /// <summary>
    /// Whether the text speaks of the agent in the third person: one of <see cref="ThirdPersonWords"/> as a whole word,
    /// ignoring case (a contraction such as "she's" breaks at its apostrophe).
    /// </summary>
    internal static bool Mentioned(string text, IReadOnlyList<string> pronouns)
    {
        foreach (var word in ThirdPersonWords(pronouns))
            if (ChannelAgentNameMatcher.ContainsWord(text, word)) return true;
        return false;
    }
}
