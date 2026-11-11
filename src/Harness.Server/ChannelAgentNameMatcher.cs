using System.Buffers;
using System.Globalization;
using System.Text;

internal static class ChannelAgentNameMatcher
{
    /// <summary>
    /// Whether the text names the agent. Two readings, either of which is enough:
    /// the name as written, case ignored, with no word character on either side (so a possessive or any punctuation
    /// after it still names the agent: "Claudia's", "Claudia," "Claudia?"; "renovation" does not name "Nova");
    /// or the name's words in order as whole words, read as the voice stop word reads them
    /// (<see cref="ChannelVoiceStopWord.Tokens"/>: punctuation and spacing between and around the words ignored, so
    /// "Dr Ada" and "Dr., Ada" name "Dr. Ada"). The second reading is what makes every name the stop word accepts
    /// also name the agent; the first keeps everything that named it before the two were joined.
    /// </summary>
    internal static bool IsPresent(string transcript, string agentName)
    {
        if (IsLiterallyPresent(transcript, agentName)) return true;
        var name = ChannelVoiceStopWord.Tokens(agentName);
        if (name.Count == 0) return false;
        var words = ChannelVoiceStopWord.Tokens(transcript);
        for (var start = 0; start + name.Count <= words.Count; start++)
        {
            var matched = true;
            for (var index = 0; matched && index < name.Count; index++)
            {
                var word = words[start + index];
                // The name's last word may carry what an apostrophe adds to it ("Ada's", "Ada'll").
                matched = word == name[index] || index == name.Count - 1
                    && word.Length > name[index].Length + 1 && word[name[index].Length] == '\''
                    && word.StartsWith(name[index], StringComparison.Ordinal);
            }
            if (matched) return true;
        }
        return false;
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
        return status == OperationStatus.Done
            && (Rune.IsLetterOrDigit(value)
                || Rune.GetUnicodeCategory(value) is UnicodeCategory.LetterNumber
                    or UnicodeCategory.OtherNumber or UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark
                    or UnicodeCategory.ConnectorPunctuation);
    }
}
