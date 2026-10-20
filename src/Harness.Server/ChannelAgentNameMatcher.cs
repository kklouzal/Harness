using System.Buffers;
using System.Globalization;
using System.Text;

internal static class ChannelAgentNameMatcher
{
    // Compare the configured phrase literally, independent of server culture.
    // Adjacent Unicode word characters would make it part of a different name/word.
    internal static bool IsPresent(string transcript, string agentName)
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
