using System.Text;

/// <summary>
/// Python's string semantics where the reference runtime depends on them: code point lengths, <c>str.lower()</c>,
/// <c>str.isspace()</c> and the Unicode <c>\w</c> of its regular expressions (letters and numbers of every script and
/// the underscore; not combining marks, unlike .NET's <c>\w</c>).
/// </summary>
internal static class PythonText
{
    /// <summary>A character class matching Python's Unicode <c>\w</c>.</summary>
    internal const string Word = @"[\p{L}\p{N}_]";
    /// <summary>Python's <c>\W</c>.</summary>
    internal const string NotWord = @"[^\p{L}\p{N}_]";
    /// <summary>Python's <c>\b</c> before a word character.</summary>
    internal const string StartBoundary = @"(?<![\p{L}\p{N}_])";
    /// <summary>Python's <c>\b</c> after a word character.</summary>
    internal const string EndBoundary = @"(?![\p{L}\p{N}_])";
    /// <summary>Python's Unicode <c>\s</c>: .NET's plus the information separators U+001C to U+001F.</summary>
    internal const string Space = @"[\s\x1C-\x1F]";

    internal static bool IsSpace(char value) => char.IsWhiteSpace(value) || value is >= '\x1C' and <= '\x1F';

    internal static string Strip(string text) => RightStrip(LeftStrip(text));

    internal static string LeftStrip(string text)
    {
        var start = 0;
        while (start < text.Length && IsSpace(text[start])) start++;
        return text[start..];
    }

    internal static string RightStrip(string text)
    {
        var end = text.Length;
        while (end > 0 && IsSpace(text[end - 1])) end--;
        return text[..end];
    }

    /// <summary><c>str.lower()</c>: full lowercase mapping, whose only unconditional multi-character case is U+0130.</summary>
    internal static string Lower(string text)
    {
        var ascii = true;
        foreach (var value in text)
            if (value > 0x7F) { ascii = false; break; }
        if (ascii) return text.ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == 0x130) builder.Append("i̇");
            else builder.Append(Rune.ToLowerInvariant(rune).ToString());
        }
        return builder.ToString();
    }

    internal static int CodePointLength(string text)
    {
        var length = 0;
        foreach (var _ in text.EnumerateRunes()) length++;
        return length;
    }

    /// <summary>The first <paramref name="count"/> code points (Python's <c>text[:count]</c>).</summary>
    internal static string TakeCodePoints(string text, int count)
    {
        var index = 0;
        for (var taken = 0; taken < count && index < text.Length; taken++)
            index += char.IsSurrogatePair(text, index) ? 2 : 1;
        return text[..index];
    }

    /// <summary>Python's <c>" ".join(text.split())</c>: whitespace runs become one space, none at either end.</summary>
    internal static string CollapseSpace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pending = false;
        foreach (var value in text)
        {
            if (IsSpace(value))
            {
                pending = builder.Length > 0;
                continue;
            }
            if (pending) builder.Append(' ');
            pending = false;
            builder.Append(value);
        }
        return builder.ToString();
    }
}
