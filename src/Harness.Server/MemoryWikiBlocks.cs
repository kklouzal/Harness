using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;

// A Wiki page as its top-level units (docs/memory.md "Block provenance"): the units the append tidy dedupes
// (MemoryWikiTidy) and the units the change review addresses and Core records provenance for. Each item of a top-level
// list (with its nested content) is a unit, and every other top-level block (heading, paragraph, table, code, quote, HTML)
// is one; the text between those (link reference definitions, adjacent ones together) is a unit of its own, so the units and
// the whitespace between them are the whole page. Stored provenance is matched by these units: changing them discards it.
internal static partial class MemoryWikiBlocks
{
    // Start/End: the unit's source span (Lines). Key: its identity for deduplication and provenance (Key). List: the index
    // of the top-level list holding it, or -1. Marker: a list item's leading indentation, marker and following space.
    // Heading: a heading block.
    internal sealed record Unit(int Start, int End, string Text, string Key, int List, string? Marker, bool Heading = false)
    {
        internal string Hash => HashOf(Key);
    }

    internal static IReadOnlyList<Unit> Parse(string markdown)
    {
        var units = new List<Unit>();
        var cursor = 0;
        var lists = 0;
        foreach (var block in Markdown.Parse(markdown, MemoryWikiEditorial.Pipeline))
        {
            if (block is LinkReferenceDefinition) continue;
            var (start, end) = Lines(markdown, block);
            if (block is ListBlock list)
            {
                foreach (var item in list)
                {
                    var (itemStart, itemEnd) = Lines(markdown, item);
                    itemStart = Math.Max(itemStart, cursor);
                    if (itemEnd <= itemStart) continue;
                    Gap(itemStart);
                    var text = markdown[itemStart..itemEnd];
                    units.Add(new(itemStart, itemEnd, text, Key(text, item), lists, MarkerPattern().Match(text) is { Success: true } marker ? marker.Value : null));
                    cursor = itemEnd;
                }
                lists++;
                cursor = Math.Max(cursor, end);
                continue;
            }
            start = Math.Max(start, cursor);
            if (end <= start) continue;
            Gap(start);
            units.Add(new(start, end, markdown[start..end], Key(markdown[start..end], block), -1, null, block is HeadingBlock));
            cursor = end;
        }
        Gap(markdown.Length);
        return units;

        // Non-whitespace text outside every block span, from its first nonblank line to the end of its last nonblank line.
        void Gap(int until)
        {
            if (until <= cursor || markdown.AsSpan(cursor, until - cursor).IsWhiteSpace()) { cursor = Math.Max(cursor, until); return; }
            var first = cursor;
            while (char.IsWhiteSpace(markdown[first])) first++;
            while (first > cursor && markdown[first - 1] != '\n') first--;
            var last = until;
            while (char.IsWhiteSpace(markdown[last - 1])) last--;
            var text = markdown[first..last];
            units.Add(new(first, last, text, Key(text, null), -1, null));
            cursor = until;
        }
    }

    // A unit's identity: its text with whitespace collapsed, or, for a unit holding code or HTML (where indentation can be
    // meaning), its lines without trailing whitespace.
    internal static string Key(string unit, Block? block)
    {
        var exact = block is CodeBlock or HtmlBlock
            || block is ContainerBlock container && container.Descendants().Any(child => child is CodeBlock or HtmlBlock);
        return exact ? "\0" + string.Join('\n', unit.Split('\n').Select(line => line.TrimEnd())) : Normalize(unit);
    }

    internal static string HashOf(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

    // A block's source from the start of its first line to the end of its last nonblank line (without the line break), so
    // leading indentation stays with it. A list item's span can end with the line break or blank line after it.
    internal static (int Start, int End) Lines(string markdown, Block block)
    {
        var start = Math.Clamp(block.Span.Start, 0, markdown.Length);
        while (start > 0 && markdown[start - 1] != '\n') start--;
        var end = Math.Min(block.Span.End + 1, markdown.Length);
        while (end < markdown.Length && markdown[end] is not ('\n' or '\r')) end++;
        while (end > start)
        {
            var lineBreak = markdown.LastIndexOf('\n', end - 1, end - start);
            if (lineBreak < 0 || !markdown.AsSpan(lineBreak + 1, end - lineBreak - 1).IsWhiteSpace()) break;
            end = lineBreak;
        }
        if (end > start && markdown[end - 1] == '\r') end--;
        return (start, end);
    }

    internal static string Normalize(string text)
    {
        var normalized = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character)) normalized.Append(character);
            else if (normalized.Length > 0 && normalized[^1] != ' ') normalized.Append(' ');
        }
        if (normalized.Length > 0 && normalized[^1] == ' ') normalized.Length--;
        return normalized.ToString();
    }

    internal static bool StartsListItem(string text) => MarkerPattern().IsMatch(text);

    [GeneratedRegex(@"\A[ \t]{0,3}(?:[-*+]|[0-9]{1,9}[.)])(?:[ \t]+|(?=\r?\n|\z))")]
    private static partial Regex MarkerPattern();
}
