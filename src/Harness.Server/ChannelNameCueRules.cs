using System.Text.RegularExpressions;

/// <summary>Deterministic name cues used by direct channel addressing.</summary>
internal static class ChannelNameCueRules
{
    internal const string Call = "call";
    internal const string Mention = "mention";

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string B = PythonText.StartBoundary;
    private const string E = PythonText.EndBoundary;
    private const string S = PythonText.Space;

    private static readonly Regex WordPattern = new("[a-z0-9']+", RegexOptions.CultureInvariant);
    // The live rule's reading of a name with letters outside a-z (ChannelAgentNameMatcher.Classify).
    private static readonly Regex UnicodeWordPattern = new(@"[\p{L}\p{N}']+", RegexOptions.CultureInvariant);

    // Words that may come before a name that calls someone.
    private static readonly HashSet<string> Lead = [.. """
        hey oi hi hello excuse me sorry right ok okay well listen look yo ah um uh so and now please thanks thank you
        dear good morning evening afternoon night sir madam ma'am miss mister oh
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    private static readonly Regex Neighbour = new(B + "(talking to|talking with|chatting with|chatting to|speaking to|speaking with|sitting with|standing with|"
        + "next to|beside|with)" + S + "+(the" + S + "+)?$", Options);
    private static readonly Regex TrailingThe = new(B + "the$", Options);
    private static readonly Regex Possessive = new(@"^['’]s" + E, RegexOptions.CultureInvariant);

    private static List<string> Words(string text, bool unicode)
    {
        var words = new List<string>();
        foreach (Match match in (unicode ? UnicodeWordPattern : WordPattern).Matches(PythonText.Lower(text)))
        {
            var word = match.Value.Trim('\'');
            if (word.Length > 0) words.Add(word);
        }
        return words;
    }

    private static List<string> NameParts(string name, bool unicode)
    {
        var parts = Words(name, unicode);
        if (parts.Count > 1 && parts[0] == "the") parts.RemoveAt(0);
        return parts;
    }

    // Names repeat (the same few people in every request), so their patterns are kept; the bound only stops growth.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> NamePatterns = new(StringComparer.Ordinal);

    private static Regex NamePattern(List<string> parts)
    {
        var key = string.Join('\n', parts);
        if (NamePatterns.TryGetValue(key, out var pattern)) return pattern;
        if (NamePatterns.Count >= 1_024) NamePatterns.Clear();
        return NamePatterns.GetOrAdd(key, _ => new(B + string.Join(PythonText.NotWord + "+", parts.Select(Regex.Escape)) + E, Options));
    }

    /// <summary>
    /// How the line uses a name (the reference's <c>name_use</c>, guide 0.3): <see cref="Call"/> when it calls that person
    /// (at the start, after a greeting or "hey", or set off by commas, or at the end after a comma), <see cref="Mention"/>
    /// when it only talks about them ("tell Wren", "talking to the mechanic", "Wren's horse"), null when the name is
    /// absent. <paramref name="unicodeName"/> reads the name's words with every script's letters instead of only a-z and
    /// 0-9, which the reference does; the line is read the same either way.
    /// </summary>
    internal static string? NameUse(string name, string text, bool unicodeName = false)
    {
        var parts = NameParts(name, unicodeName);
        if (parts.Count == 0) return null;
        string? use = null;
        foreach (Match match in NamePattern(parts).Matches(text))
        {
            var before = text[..match.Index];
            var after = text[(match.Index + match.Length)..];
            var b = PythonText.RightStrip(before);
            if (TrailingThe.IsMatch(b)) b = PythonText.RightStrip(TrailingThe.Replace(b, "", 1));
            // Only the words since the last comma or full stop count as a lead-in.
            var clause = b[(b.LastIndexOfAny([',', '.', '!', '?', ';', ':']) + 1)..];
            var lead = Words(clause, unicodeName).All(Lead.Contains);
            var opens = b.Length == 0 || ",!.?:;".Contains(b[^1]) || lead;
            var stripped = PythonText.LeftStrip(after);
            var closes = PythonText.Strip(after).Length == 0 || ",!.?:;".Contains(stripped[0]);
            if (Neighbour.IsMatch(before)) use ??= Mention;
            else if (Possessive.IsMatch(after)) use ??= Mention;
            else if (opens && (closes || lead || b.Length == 0)) return Call;
            else use = Mention;
        }
        return use;
    }
}
