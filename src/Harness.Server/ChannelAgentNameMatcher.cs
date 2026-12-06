using System.Buffers;
using System.Globalization;
using System.Text;

/// <summary>How a message uses the agent's name (<see cref="ChannelAgentNameMatcher.Classify"/>).</summary>
internal enum ChannelNameUse { Absent, Mentioned, Called }

internal static class ChannelAgentNameMatcher
{
    /// <summary>The disposition detail of an unaddressed message that names the agent without calling it.</summary>
    internal const string NameMentionedDetail = "name_mentioned";

    /// <summary>
    /// Whether the text calls the agent by name ("Only respond when named", docs/channels.md#only-when-addressed): the name
    /// is present (<see cref="IsPresent"/>, with its equivalences) and the name cue rules read it as a call
    /// (<see cref="ChannelNameCueRules.NameUse"/>, guide 0.3: at the start, after a greeting or lead-in, set off by commas, or at
    /// the end after a comma). "tell Claudia", "Claudia's idea" and "talking to Claudia" are mentions. The forms tried are
    /// the name as written and without its punctuation. A name whose letters the reference's a-z reading would lose
    /// ("Élise") is read with every script's letters; a name it cannot read at all (punctuation only) counts as called
    /// whenever present, as before.
    /// </summary>
    /// <param name="speech">The text is a speech-to-text transcript. A word the transcript misheard for a one-word
    /// name (<see cref="IsSpeechVariant"/>: "Gladia", "Laudia" or "Baudia" for "Claudia") also calls the agent when it is
    /// used as a call; it never counts as a mention. Round 35 (review/feature-audit-20261111/audience-r35.md) measured it on
    /// the voice corpus: every such word found in about 39,000 lines was the agent's name.</param>
    internal static ChannelNameUse Classify(string transcript, string agentName, bool speech = false)
    {
        var use = ClassifyName(transcript, agentName);
        return use != ChannelNameUse.Called && speech && CallsBySpeechVariant(transcript, agentName) ? ChannelNameUse.Called : use;
    }

    /// <summary>
    /// The minimum length (letters) of a name whose speech-to-text variants are recognised: the measured name's (7). Shorter
    /// names were not measured and sit closer to common words ("organ" for "Morgan", "hunger" for "Hunter").
    /// </summary>
    internal const int MinVariantNameLength = 7;

    /// <summary>The most edits a speech-to-text variant may be from the name.</summary>
    private const int VariantEdits = 2;

    /// <summary>
    /// Whether <paramref name="word"/> is a speech-to-text variant of a one-word name of at least
    /// <see cref="MinVariantNameLength"/> letters: another word (case ignored) at most <see cref="VariantEdits"/> edits away, no
    /// more than that shorter, ending in the name's last two letters ("Claude" is not "Claudia").
    /// </summary>
    internal static bool IsSpeechVariant(string word, string agentName)
    {
        var name = Letters(agentName);
        var candidate = Letters(word);
        if (name is null || candidate is null || name.Length < MinVariantNameLength) return false;
        return candidate.Length >= name.Length - VariantEdits && !candidate.SequenceEqual(name)
            && candidate[^2..].SequenceEqual(name[^2..]) && EditDistance(candidate, name, VariantEdits) <= VariantEdits;
    }

    private static bool CallsBySpeechVariant(string transcript, string agentName)
    {
        if (Letters(agentName) is not { Length: >= MinVariantNameLength }) return false;
        // Each word of letters (whole runes, so a letter outside the basic plane stays in its word) is a candidate.
        var start = -1;
        for (var index = 0; index <= transcript.Length;)
        {
            var (letter, width) = (false, 1);
            if (index < transcript.Length && Rune.TryGetRuneAt(transcript, index, out var rune))
                (letter, width) = (Rune.IsLetter(rune), rune.Utf16SequenceLength);
            if (letter && start < 0) start = index;
            if (!letter && start >= 0)
            {
                var word = transcript[start..index];
                start = -1;
                if (IsSpeechVariant(word, agentName)
                    && ChannelNameCueRules.NameUse(word, transcript, word.Any(character => character > 0x7F)) == ChannelNameCueRules.Call)
                    return true;
            }
            index += width;
        }
        return false;
    }

    // The name's letters, lower-cased, when it is one word of letters only; else null.
    private static int[]? Letters(string text)
    {
        var runes = new List<int>();
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune)) return null;
            runes.Add(Rune.ToLowerInvariant(rune).Value);
        }
        return runes.Count == 0 ? null : [.. runes];
    }

    // Levenshtein distance, stopping early once every path exceeds the bound.
    private static int EditDistance(int[] a, int[] b, int bound)
    {
        if (Math.Abs(a.Length - b.Length) > bound) return bound + 1;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var best = current[0];
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                best = Math.Min(best, current[j]);
            }
            if (best > bound) return bound + 1;
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    private static ChannelNameUse ClassifyName(string transcript, string agentName)
    {
        if (!IsPresent(transcript, agentName)) return ChannelNameUse.Absent;
        var plain = WithoutPunctuation(agentName);
        var read = false;
        foreach (var form in plain.Length > 0 && plain != agentName ? [agentName, plain] : new[] { agentName })
        {
            var unicode = form.Any(character => character > 0x7F && char.IsLetterOrDigit(character));
            switch (ChannelNameCueRules.NameUse(form, transcript, unicode))
            {
                case ChannelNameCueRules.Call: return ChannelNameUse.Called;
                case ChannelNameCueRules.Mention: read = true; break;
            }
        }
        return read ? ChannelNameUse.Mentioned : ChannelNameUse.Called;
    }

    /// <summary>
    /// Whether the text names the agent: the name as written, case ignored, with no word character on either side.
    /// A possessive or any punctuation around it therefore still names the agent ("Claudia's", "Claudia," "Claudia?"),
    /// and "renovation" does not name "Nova". A name that itself contains punctuation is also matched without it,
    /// because speech-to-text and people drop it: "Dr Ada" names "Dr. Ada", which is the reading the voice stop word
    /// (<see cref="ChannelVoiceStopWord"/>) already gave that name. Nothing else is loosened: punctuation or extra
    /// spaces the name does not have, put between its words, do not name it ("Ada, Lovelace" for "Ada Lovelace").
    /// </summary>
    internal static bool IsPresent(string transcript, string agentName)
    {
        if (ContainsWord(transcript, agentName)) return true;
        var plain = WithoutPunctuation(agentName);
        return plain.Length > 0 && plain != agentName && ContainsWord(transcript, plain);
    }

    // The name's letters, digits, marks and connectors with single spaces between its words; its punctuation and
    // symbols become word breaks ("Dr. Ada" and "Dr.Ada" are "Dr Ada"; "Nova-7" is "Nova 7").
    private static string WithoutPunctuation(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (IsWordRune(rune)) builder.Append(rune.ToString());
            else if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
        }
        return builder.ToString().TrimEnd();
    }

    /// <summary>Whether <paramref name="word"/> occurs in the transcript, ignoring case, with no word character (letter, digit,
    /// mark or connector, whole runes) just before or after it.</summary>
    internal static bool ContainsWord(string transcript, string word)
    {
        if (word.Length == 0) return false;
        var start = 0;
        while (start <= transcript.Length - word.Length)
        {
            var at = transcript.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return false;
            var end = at + word.Length;
            if (!IsWordCharacter(transcript.AsSpan(0, at), fromEnd: true)
                && !IsWordCharacter(transcript.AsSpan(end), fromEnd: false))
                return true;
            start = at + 1;
        }
        return false;
    }

    private static bool IsWordCharacter(ReadOnlySpan<char> text, bool fromEnd)
    {
        Rune value;
        var status = fromEnd
            ? Rune.DecodeLastFromUtf16(text, out value, out _)
            : Rune.DecodeFromUtf16(text, out value, out _);
        return status == OperationStatus.Done && IsWordRune(value);
    }

    private static bool IsWordRune(Rune value) => Rune.IsLetterOrDigit(value)
        || Rune.GetUnicodeCategory(value) is UnicodeCategory.LetterNumber
            or UnicodeCategory.OtherNumber or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
            or UnicodeCategory.ConnectorPunctuation;
}
