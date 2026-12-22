using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>
/// JSON text from programs whose strings are UTF-16 (Node's language servers, linters and MCP servers) can escape half of a
/// surrogate pair: text cut inside an emoji is written as <c>\ud83d</c>. System.Text.Json parses the document and then
/// throws <see cref="InvalidOperationException"/> when that string is read, which would lose the whole reply over one
/// character. <see cref="RepairSurrogates(Span{byte}, bool)"/> runs before the parser at those boundaries.
/// </summary>
internal static class JsonEscapes
{
    /// <summary>The most bytes a call that is not final leaves unsettled: an escaped high surrogate and a cut escape after it.</summary>
    internal const int MaximumUnsettledBytes = 11;

    /// <summary>
    /// Rewrites every escape of an unpaired surrogate in place as <c>\ufffd</c>, which has the same length. Returns how many
    /// bytes from the start are settled: all of them when <paramref name="final"/>, else up to an escape that the bytes still
    /// to come may complete.
    /// </summary>
    internal static int RepairSurrogates(Span<byte> json, bool final = true)
    {
        var at = 0;
        while (at < json.Length)
        {
            var next = json[at..].IndexOf((byte)'\\');
            if (next < 0) break;
            at += next;
            var rest = json[at..];
            if (rest.Length < 2 || rest[1] == 'u' && rest.Length < 6)
            {
                if (final) break;
                return at;
            }
            if (rest[1] != 'u')
            {
                at += 2; // \\ and the single-character escapes
                continue;
            }
            if (Unit(rest) is { } unit && char.IsSurrogate(unit))
            {
                var after = rest[6..];
                if (char.IsHighSurrogate(unit))
                {
                    if (after.Length >= 6 && Unit(after) is { } low && char.IsLowSurrogate(low))
                    {
                        at += 12;
                        continue;
                    }
                    if (!final && after.Length < 6 && "\\u"u8.StartsWith(after[..Math.Min(after.Length, 2)])) return at;
                }
                "fffd"u8.CopyTo(rest[2..]);
            }
            at += 6;
        }
        return json.Length;
    }

    /// <summary>The JSON text with every escape of an unpaired surrogate as <c>\ufffd</c>.</summary>
    internal static string RepairSurrogates(string json)
    {
        if (!json.Contains("\\u", StringComparison.Ordinal)) return json;
        var bytes = Encoding.UTF8.GetBytes(json);
        RepairSurrogates(bytes.AsSpan());
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// Whether some name or string of the JSON text cannot be read, which <see cref="JsonDocument"/> reports only by throwing
    /// when it is.
    /// </summary>
    internal static bool HasUnpairedSurrogate(string json) => RepairSurrogates(json) != json;

    // The code unit of a \uXXXX escape; null for anything else, which the parser reports.
    private static char? Unit(ReadOnlySpan<byte> escape) =>
        escape[0] == '\\' && escape[1] == 'u' && ushort.TryParse(escape[2..6], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit)
            ? (char)unit
            : null;
}
