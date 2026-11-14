using Markdig;
using Markdig.Syntax;
using System.Text;

// The lossless deterministic tidy Core applies to the page an append produces
// (docs/memory.md#curation). An additions-only append cannot rewrite, so a model
// that restates sections under headings the page already has would otherwise
// grow the page as a diary, and the editorial lint asking it to combine them
// could never be acted on.
//
// Top-level headings key sections by their heading path: the stack of (level,
// heading text with whitespace collapsed, case folded and any closing #s
// removed). A later section with an already-seen path is merged into the first:
// its blocks follow that section's own blocks, and its subsections merge or are
// added as that section's children. Sections are emitted as a tree in
// first-occurrence order (a section's own blocks, then its subsections); content
// before the first heading is the root section's own blocks. Within one
// section's own blocks, a unit that repeats an earlier kept unit verbatim
// (whitespace-normalized; a unit holding code or HTML only ignores trailing
// whitespace) is dropped: each item of a top-level list (with its
// nested content; kept items stay one list with their original separators), each
// other top-level block whole (paragraph, code, table, quote, HTML). Units under
// MinDedupeLength characters and thematic breaks are never dropped, and nothing
// is compared across sections. Retained blocks keep their source bytes; a page
// with nothing to merge or drop is returned unchanged, and a pass whose rewrite
// would nest a moved block in a list changes nothing.
internal static class MemoryWikiTidy
{
    internal const int MinDedupeLength = 12;

    // A rewritten page is parsed again: joining merged sections can change what
    // follows a heading of a skipped level, so one pass alone is not idempotent.
    // Every changing pass removes a heading or a unit of non-whitespace text and
    // adds only whitespace separators, so the loop ends.
    internal static string Tidy(string markdown)
    {
        while (TidyOnce(markdown) is { } tidied) markdown = tidied;
        return markdown;
    }

    // The rewritten page, or null when nothing merges or drops. Also null when
    // anything other than whitespace lies outside the top-level block spans,
    // which a rewrite from those spans could not carry losslessly.
    private static string? TidyOnce(string markdown)
    {
        var document = Markdown.Parse(markdown, MemoryWikiEditorial.Pipeline);
        var root = new Section(null);
        var sections = new Dictionary<string, Section>(StringComparer.Ordinal);
        var path = new List<(int Level, string Key, Section Section)>();
        var current = root;
        var changed = false;
        var cursor = 0;
        foreach (var block in document)
        {
            var (start, end) = Lines(markdown, block);
            if (start < cursor || !string.IsNullOrWhiteSpace(markdown[cursor..start])) return null;
            var previousBlockEnd = cursor;
            cursor = end;
            switch (block)
            {
                case HeadingBlock heading:
                    path.RemoveAll(entry => entry.Level >= heading.Level);
                    var parent = path.Count == 0 ? root : path[^1].Section;
                    var text = HeadingKey(markdown[start..end], heading.IsSetext);
                    var key = (path.Count == 0 ? "" : path[^1].Key) + "\n" + heading.Level.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + text;
                    if (sections.TryGetValue(key, out var existing)) changed = true;
                    else
                    {
                        existing = new Section(new(markdown[start..end], start, end, previousBlockEnd));
                        sections.Add(key, existing);
                        parent.Children.Add(existing);
                    }
                    path.Add((heading.Level, key, existing));
                    current = existing;
                    break;
                case ListBlock list:
                    var kept = new StringBuilder();
                    var (keptStart, keptEnd, previousEnd) = (-1, -1, -1);
                    foreach (var item in list)
                    {
                        var (itemStart, itemEnd) = Lines(markdown, item);
                        if (itemStart < start || itemEnd > end
                            || previousEnd >= 0 && (itemStart < previousEnd || !string.IsNullOrWhiteSpace(markdown[previousEnd..itemStart])))
                            return null;
                        // A kept item is joined by the separator before it in the source, so a tight
                        // or loose list keeps its shape when an item is dropped.
                        var separator = previousEnd < 0 ? "" : markdown[previousEnd..itemStart];
                        previousEnd = itemEnd;
                        if (!current.Keep(markdown[itemStart..itemEnd], item)) { changed = true; continue; }
                        if (kept.Length > 0) kept.Append(separator);
                        kept.Append(markdown, itemStart, itemEnd - itemStart);
                        if (keptStart < 0) keptStart = itemStart;
                        keptEnd = itemEnd;
                    }
                    // Without its first item the list no longer follows its source predecessor directly.
                    if (kept.Length > 0) current.Blocks.Add(new(kept.ToString(), keptStart, keptEnd, keptStart == start ? previousBlockEnd : -1));
                    break;
                case ThematicBreakBlock:
                    current.Blocks.Add(new(markdown[start..end], start, end, previousBlockEnd));
                    break;
                default:
                    if (current.Keep(markdown[start..end], block)) current.Blocks.Add(new(markdown[start..end], start, end, previousBlockEnd));
                    else changed = true;
                    break;
            }
        }
        if (!changed || !string.IsNullOrWhiteSpace(markdown[cursor..])) return null;
        var parts = new List<Part>();
        root.Emit(parts);
        // A part that still directly follows its source predecessor keeps the source separator
        // (or leading whitespace); any other join is a blank line, which ends every preceding block.
        var tidied = new StringBuilder(markdown.Length);
        var emittedEnd = 0;
        var starts = new List<int>(parts.Count);
        foreach (var part in parts)
        {
            tidied.Append(part.PreviousEnd == emittedEnd ? markdown[part.PreviousEnd..part.Start] : "\n\n");
            starts.Add(tidied.Length);
            tidied.Append(part.Text);
            emittedEnd = part.End;
        }
        var result = tidied.Append(markdown, cursor, markdown.Length - cursor).ToString();
        return KeepsStructure(result, starts) ? result : null;
    }

    // A blank line ends a paragraph, quote, fence or HTML block, but a moved
    // part indented to a preceding list's content column (an indented code
    // block, an indented paragraph or heading) would continue that list item
    // instead. The rewrite is kept only when every part still starts a
    // top-level block or a top-level list item (a list may join the list
    // before it); otherwise the pass changes nothing.
    private static bool KeepsStructure(string tidied, List<int> starts)
    {
        var blockStarts = new HashSet<int>();
        foreach (var block in Markdown.Parse(tidied, MemoryWikiEditorial.Pipeline))
        {
            blockStarts.Add(Lines(tidied, block).Start);
            if (block is ListBlock list)
                foreach (var item in list) blockStarts.Add(Lines(tidied, item).Start);
        }
        return starts.TrueForAll(blockStarts.Contains);
    }

    // A block's source from the start of its first line to the end of its last
    // nonblank line (without the line break), so leading indentation stays with
    // it. A list item's span can end with the line break or blank line after it.
    private static (int Start, int End) Lines(string markdown, Block block)
    {
        var start = block.Span.Start;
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

    // CommonMark heading text: an ATX heading without its opening run and a
    // closing run of #s (which needs a preceding space or nothing before it);
    // a setext heading without its underline.
    private static string HeadingKey(string source, bool setext)
    {
        if (setext) return Normalize(source[..source.TrimEnd().LastIndexOf('\n')]).ToLowerInvariant();
        var text = source.Trim().TrimStart('#').TrimEnd();
        var end = text.Length;
        while (end > 0 && text[end - 1] == '#') end--;
        if (end == 0 || text[end - 1] is ' ' or '\t') text = text[..end];
        return Normalize(text).ToLowerInvariant();
    }

    private static string Normalize(string text)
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

    // A retained unit's text and source range; PreviousEnd is where the source block before it ended.
    private sealed record Part(string Text, int Start, int End, int PreviousEnd);

    private sealed class Section(Part? heading)
    {
        internal List<Part> Blocks { get; } = [];
        internal List<Section> Children { get; } = [];
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);

        // False for a unit that verbatim repeats a unit already kept in this section.
        // Code and HTML keep their whitespace (indentation can be meaning there), so a
        // unit holding either compares by its lines without trailing whitespace.
        internal bool Keep(string unit, Block block)
        {
            var exact = block is CodeBlock or HtmlBlock
                || block is ContainerBlock container && container.Descendants().Any(child => child is CodeBlock or HtmlBlock);
            var normalized = Normalize(unit);
            return normalized.Length < MinDedupeLength
                || seen.Add(exact ? "\0" + string.Join('\n', unit.Split('\n').Select(line => line.TrimEnd())) : normalized);
        }

        internal void Emit(List<Part> parts)
        {
            if (heading is not null) parts.Add(heading);
            parts.AddRange(Blocks);
            foreach (var child in Children) child.Emit(parts);
        }
    }
}
