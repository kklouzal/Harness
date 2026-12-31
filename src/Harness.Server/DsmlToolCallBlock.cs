// DeepSeek's DSML tool-call block, found at the end of a reply that a server returned as text:
//
//   <｜DSML｜ calls>
//   <｜DSML｜ invoke name="NAME">
//   <｜DSML｜ parameter name="KEY" string="true|false">VALUE</｜DSML｜ parameter>
//   </｜DSML｜ invoke>
//   </｜DSML｜ calls>
//
// The bars are U+FF5C. V4.1 writes a space after the second bar; V4 writes none and names the outer tag tool_calls.
// Wrong spacing is one reason a server rejects a block, so any white space (or none) is accepted there and between
// tags, and either outer name with either spacing. This only reads names: what they mean is the caller's rule.
//
// The block must end the reply. That alone keeps an example an example: one in a closed code fence is followed by the
// fence, a quoted one by its quote. A quote or fence that is still open before the block is ignored, because it is
// another reason a server takes a real call for quoted text.
//
// A model also breaks the format itself (a tag left open, another name for one, other bars). Such a reply has no names
// to read, but it is a call all the same: IsBrokenCall.
internal static class DsmlToolCallBlock
{
    private const string Marker = "｜DSML｜";

    // One name per invoke, in order, as the model wrote it.
    internal sealed record Block(IReadOnlyList<string> ToolNames, bool MissingCloser);

    private enum TagKind : byte { CallsOpener, CallsCloser, InvokeOpener, InvokeCloser, ParameterOpener, ParameterCloser }

    private readonly record struct Tag(TagKind Kind, int Start, int End, int NameStart, int NameLength);

    // Where a reading of the block can stand between two tags.
    [Flags]
    private enum Place : byte { None = 0, Calls = 1, Invoke = 2, Value = 4 }

    /// <summary>The block that ends <paramref name="text"/> (trimmed), or null. Prose may come before a complete block;
    /// only a block that is the whole reply may lack its outer closer.</summary>
    internal static Block? Read(ReadOnlySpan<char> text)
    {
        if (!text.EndsWith(">", StringComparison.Ordinal) || !text.Contains(Marker, StringComparison.Ordinal)) return null;
        var tags = ReadTags(text);
        if (tags.Count == 0 || tags[^1].End != text.Length) return null;
        var closed = tags[^1].Kind == TagKind.CallsCloser;
        var completes = CompletingPlaces(text, tags, closed);
        var start = FindStart(tags, completes, closed);
        if (start < 0) return null;

        var names = new List<string>();
        var place = Place.Calls;
        for (var index = start + 1; index < tags.Count; index++)
        {
            var tag = tags[index];
            switch (place, tag.Kind)
            {
                case (Place.Calls, TagKind.InvokeOpener):
                    names.Add(text.Slice(tag.NameStart, tag.NameLength).ToString());
                    place = Place.Invoke;
                    break;
                case (Place.Invoke, TagKind.ParameterOpener):
                    place = Place.Value;
                    break;
                case (Place.Invoke, TagKind.InvokeCloser):
                    place = Place.Calls;
                    break;
                // The value ends at the first closer from which the rest still reads as the block.
                case (Place.Value, TagKind.ParameterCloser) when completes[index + 1].HasFlag(Place.Invoke):
                    place = Place.Invoke;
                    break;
            }
        }
        return new(names, !closed);
    }

    private enum MarkupKind : byte { Outer, Invoke, Parameter }

    private readonly record struct Markup(MarkupKind Kind, bool Closer, int Start, int End);

    /// <summary>Whether <paramref name="text"/> (trimmed), which is no block that can be read, still ends with DSML markup
    /// or is nothing but such markup cut off. As for a whole block, markup that anything follows is an example.</summary>
    internal static bool IsBrokenCall(ReadOnlySpan<char> text)
    {
        if (!text.Contains("DSML", StringComparison.OrdinalIgnoreCase)) return false;
        var tags = ReadMarkup(text);
        if (tags.Count == 0) return false;
        var first = tags[0];
        var last = tags[^1];
        var ends = last.End == text.Length;
        // The whole reply, also cut off.
        if (first.Start == 0 && !first.Closer
            && (ends || HoldsCall(text[first.End..]) && !tags.Exists(tag => tag.Closer && tag.Kind == first.Kind))) return true;
        if (!ends || !last.Closer) return false;
        // After prose: from the opener that pairs with the final closer, which must not be only named ("a block ends with …").
        var depth = 0;
        for (var index = tags.Count - 1; index >= 0; index--)
        {
            if (tags[index].Kind != last.Kind) continue;
            if (tags[index].Closer) depth++;
            else if (--depth == 0)
            {
                if (last.Kind != MarkupKind.Outer || HoldsCall(text[tags[index].End..last.Start])) return true;
                break;
            }
        }
        // The opener is missing, or in the reply before this one (cut at the output limit). Two closers in a row are no
        // sentence either.
        return tags.Count > 1 && tags[^2].Closer && text[tags[^2].End..last.Start].IsWhiteSpace();
    }

    // What follows an opener: other tags (a model can leave the marker out of them) or JSON, and not the words of a sentence
    // ("<｜DSML｜ calls> is the tag …").
    private static bool HoldsCall(ReadOnlySpan<char> text) => text.TrimStart() is ['<' or '{', ..];

    // Anything between angle brackets that opens with the marker, whatever the bars, the case and the rest of it.
    private static List<Markup> ReadMarkup(ReadOnlySpan<char> text)
    {
        var tags = new List<Markup>();
        var position = 0;
        while (text[position..].IndexOf('<') is >= 0 and var offset)
        {
            var start = position + offset;
            position = start + 1;
            var closer = Skip(text, ref position, "/");
            if (!SkipBars(text, ref position) || !text[position..].StartsWith("DSML", StringComparison.OrdinalIgnoreCase)) continue;
            position += 4;
            if (!SkipBars(text, ref position)) continue;
            SkipWhitespace(text, ref position);
            var kind = text[position..].StartsWith("invoke", StringComparison.Ordinal) ? MarkupKind.Invoke
                : text[position..].StartsWith("parameter", StringComparison.Ordinal) ? MarkupKind.Parameter : MarkupKind.Outer;
            var length = text[position..].IndexOfAny('<', '>');
            if (length < 0) break;
            position += length;
            if (text[position] == '>') tags.Add(new(kind, closer, start, ++position));
        }
        return tags;
    }

    private static bool SkipBars(ReadOnlySpan<char> text, ref int position)
    {
        var start = position;
        while (position < text.Length && text[position] is '｜' or '|') position++;
        return position > start;
    }

    // For each tag, the places from which it and everything after it read as the rest of one block. A value may hold any
    // text, also DSML tags or a whole quoted block, so its first closer need not be its own. Working back from the end
    // of the reply settles that in one pass, without trying one closer after another.
    private static Place[] CompletingPlaces(ReadOnlySpan<char> text, List<Tag> tags, bool closed)
    {
        var completes = new Place[tags.Count + 1];
        for (var index = tags.Count - 1; index >= 0; index--)
        {
            var kind = tags[index].Kind;
            var next = completes[index + 1];
            var last = index == tags.Count - 1;
            var places = next & Place.Value;
            if (kind == TagKind.ParameterCloser && next.HasFlag(Place.Invoke)) places |= Place.Value;
            // Outside a value only white space may stand between two tags.
            if (index > 0 && text[tags[index - 1].End..tags[index].Start].IsWhiteSpace())
            {
                if (kind == TagKind.InvokeOpener && next.HasFlag(Place.Invoke)
                    || kind == TagKind.CallsCloser && last && tags[index - 1].Kind != TagKind.CallsOpener)
                    places |= Place.Calls;
                if (kind == TagKind.ParameterOpener && next.HasFlag(Place.Value)
                    || kind == TagKind.InvokeCloser && (next.HasFlag(Place.Calls) || last && !closed))
                    places |= Place.Invoke;
            }
            completes[index] = places;
        }
        return completes;
    }

    private static int FindStart(List<Tag> tags, Place[] completes, bool closed)
    {
        bool Starts(int index) => tags[index].Kind == TagKind.CallsOpener && completes[index + 1].HasFlag(Place.Calls);

        if (!closed) return tags[0].Start == 0 && Starts(0) ? 0 : -1;
        // The opener that pairs with the final closer: not that of an example earlier in the prose, nor of one quoted
        // in a value.
        var depth = 0;
        for (var index = tags.Count - 1; index >= 0; index--)
        {
            if (tags[index].Kind == TagKind.CallsCloser) depth++;
            else if (tags[index].Kind == TagKind.CallsOpener && --depth == 0)
            {
                if (Starts(index)) return index;
                break;
            }
        }
        // A value that names only one of the two outer tags breaks the pairing.
        for (var index = 0; index < tags.Count; index++)
            if (Starts(index)) return index;
        return -1;
    }

    // Reading a tag never passes the next '<', so the whole scan is linear.
    private static List<Tag> ReadTags(ReadOnlySpan<char> text)
    {
        var tags = new List<Tag>();
        var position = 0;
        while (text[position..].IndexOf('<') is >= 0 and var offset)
        {
            position += offset;
            if (ReadTag(text, position) is { } tag)
            {
                tags.Add(tag);
                position = tag.End;
            }
            else position++;
        }
        return tags;
    }

    private static Tag? ReadTag(ReadOnlySpan<char> text, int start)
    {
        var position = start + 1;
        var closer = Skip(text, ref position, "/");
        if (!Skip(text, ref position, Marker)) return null;
        SkipWhitespace(text, ref position);
        TagKind kind;
        if (Skip(text, ref position, "calls") || Skip(text, ref position, "tool_calls"))
            kind = closer ? TagKind.CallsCloser : TagKind.CallsOpener;
        else if (Skip(text, ref position, "invoke"))
            kind = closer ? TagKind.InvokeCloser : TagKind.InvokeOpener;
        else if (Skip(text, ref position, "parameter"))
            kind = closer ? TagKind.ParameterCloser : TagKind.ParameterOpener;
        else return null;

        var name = default(Range);
        if (kind is TagKind.InvokeOpener or TagKind.ParameterOpener)
        {
            if (ReadAttribute(text, ref position, "name") is not { } value) return null;
            name = value;
            // A parameter without its string attribute is still a call the server refuses.
            if (kind == TagKind.ParameterOpener && ReadAttribute(text, ref position, "string") is { } type
                && text[type] is not ("true" or "false")) return null;
        }
        SkipWhitespace(text, ref position);
        if (!Skip(text, ref position, ">")) return null;
        var (nameStart, nameLength) = name.GetOffsetAndLength(text.Length);
        return new(kind, start, position, nameStart, nameLength);
    }

    // White space, then KEY="VALUE"; the position stays where it was when that does not follow.
    private static Range? ReadAttribute(ReadOnlySpan<char> text, ref int position, string key)
    {
        var at = position;
        SkipWhitespace(text, ref at);
        if (at == position || !Skip(text, ref at, key) || !Skip(text, ref at, "=\"")) return null;
        var length = text[at..].IndexOfAny("\"<>\r\n");
        if (length <= 0 || text[at + length] != '"') return null;
        position = at + length + 1;
        return at..(at + length);
    }

    private static bool Skip(ReadOnlySpan<char> text, ref int position, string expected)
    {
        if (!text[position..].StartsWith(expected, StringComparison.Ordinal)) return false;
        position += expected.Length;
        return true;
    }

    private static void SkipWhitespace(ReadOnlySpan<char> text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
    }
}
