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
    /// is present (<see cref="IsPresent"/>, with its equivalences) and Audience's rules read it as a call
    /// (<see cref="AudienceRules.NameUse"/>, guide 0.3: at the start, after a greeting or lead-in, set off by commas, or at
    /// the end after a comma). "tell Claudia", "Claudia's idea" and "talking to Claudia" are mentions. The forms tried are
    /// the name as written and without its punctuation. A name whose letters the reference's a-z reading would lose
    /// ("Élise") is read with every script's letters; a name it cannot read at all (punctuation only) counts as called
    /// whenever present, as before.
    /// </summary>
    internal static ChannelNameUse Classify(string transcript, string agentName)
    {
        if (!IsPresent(transcript, agentName)) return ChannelNameUse.Absent;
        var plain = WithoutPunctuation(agentName);
        var read = false;
        foreach (var form in plain.Length > 0 && plain != agentName ? [agentName, plain] : new[] { agentName })
        {
            var unicode = form.Any(character => character > 0x7F && char.IsLetterOrDigit(character));
            switch (AudienceRules.NameUse(form, transcript, unicode))
            {
                case AudienceRules.Call: return ChannelNameUse.Called;
                case AudienceRules.Mention: read = true; break;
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
        if (IsLiterallyPresent(transcript, agentName)) return true;
        var plain = WithoutPunctuation(agentName);
        return plain.Length > 0 && plain != agentName && IsLiterallyPresent(transcript, plain);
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

    private static bool IsLiterallyPresent(string transcript, string agentName)
    {
        if (agentName.Length == 0) return false;
        var start = 0;
        while (start <= transcript.Length - agentName.Length)
        {
            var at = transcript.IndexOf(agentName, start, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return false;
            var end = at + agentName.Length;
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
