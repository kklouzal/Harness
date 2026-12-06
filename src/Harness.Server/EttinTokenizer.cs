using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>
/// The Ettin tokenizer (Ettin's <c>tokenizer.json</c>: NFC, byte-level BPE with GPT-2 pre-tokenization, added tokens,
/// <c>[CLS] … [SEP]</c>), implemented as the Hugging Face tokenizers library runs it, with exact ids and offsets: added
/// tokens are split out first (special ones on the original text, the others on the normalized text, leftmost-longest),
/// the rest is pre-tokenized, encoded byte by byte and merged by rank, and truncation keeps the first tokens so that the
/// special ones fit. The scorer computes only prefix IDs. The full offset encoder is the comparison oracle in tests.
/// Offsets are UTF-16 ranges of the original text; a character NFC composed is aligned to the first character it was
/// composed from, as the library aligns it.
/// </summary>
internal sealed class EttinTokenizer
{
    private readonly Dictionary<string, int> _vocabulary;
    private readonly Dictionary<(string, string), int> _ranks;
    private readonly AddedToken[] _special;
    private readonly AddedToken[] _normalizedAdded;
    private readonly int _classify;
    private readonly int _separator;
    private const int LongWordByteLength = 128;
    private static readonly char[] ByteCharacters = BuildByteCharacters();
    private static readonly string[] ByteSymbols = [.. ByteCharacters.Select(value => value.ToString())];

    private sealed record AddedToken(string Content, int Id, bool LeftStrip);

    private EttinTokenizer(Dictionary<string, int> vocabulary, Dictionary<(string, string), int> ranks,
        AddedToken[] special, AddedToken[] normalizedAdded, int classify, int separator)
    {
        (_vocabulary, _ranks, _special, _normalizedAdded, _classify, _separator) =
            (vocabulary, ranks, special, normalizedAdded, classify, separator);
    }

    /// <summary>Reads <c>tokenizer.json</c>; anything other than the shape this release ships is refused.</summary>
    internal static EttinTokenizer Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        Require(root.GetProperty("normalizer").GetProperty("type").GetString() == "NFC", "an NFC normalizer");
        var pre = root.GetProperty("pre_tokenizer");
        Require(pre.GetProperty("type").GetString() == "ByteLevel" && !pre.GetProperty("add_prefix_space").GetBoolean()
            && pre.GetProperty("use_regex").GetBoolean(), "a byte-level pre-tokenizer without prefix space");
        var model = root.GetProperty("model");
        Require(model.GetProperty("type").GetString() == "BPE" && model.GetProperty("dropout").ValueKind == JsonValueKind.Null
            && !model.GetProperty("byte_fallback").GetBoolean(), "a byte-level BPE model");
        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in model.GetProperty("vocab").EnumerateObject()) vocabulary.Add(entry.Name, entry.Value.GetInt32());
        var ranks = new Dictionary<(string, string), int>();
        var rank = 0;
        foreach (var merge in model.GetProperty("merges").EnumerateArray())
        {
            var pair = merge.ValueKind == JsonValueKind.Array
                ? (merge[0].GetString()!, merge[1].GetString()!)
                : merge.GetString()!.Split(' ') is [var left, var right] ? (left, right) : throw new InvalidDataException("A BPE merge is malformed.");
            ranks.TryAdd(pair, rank++);
        }
        var special = new List<AddedToken>();
        var normalizedAdded = new List<AddedToken>();
        foreach (var token in root.GetProperty("added_tokens").EnumerateArray())
        {
            Require(!token.GetProperty("single_word").GetBoolean() && !token.GetProperty("rstrip").GetBoolean(), "added tokens without single_word or rstrip");
            var added = new AddedToken(token.GetProperty("content").GetString()!, token.GetProperty("id").GetInt32(),
                token.GetProperty("lstrip").GetBoolean());
            (token.GetProperty("normalized").GetBoolean() ? normalizedAdded : special).Add(added);
        }
        var post = root.GetProperty("post_processor");
        Require(post.GetProperty("type").GetString() == "TemplateProcessing", "a template post-processor");
        var specials = post.GetProperty("special_tokens");
        return new(vocabulary, ranks, [.. special], [.. normalizedAdded],
            specials.GetProperty("[CLS]").GetProperty("ids")[0].GetInt32(), specials.GetProperty("[SEP]").GetProperty("ids")[0].GetInt32());
    }

    private static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidDataException($"The Ettin tokenizer.json is not the expected shape: it needs {what}.");
    }

    /// <summary>
    /// The ids and UTF-16 offsets of <paramref name="text"/> with <c>[CLS]</c> and <c>[SEP]</c>, truncated to
    /// <paramref name="maxLength"/> tokens in all (special tokens have the empty offset (0, 0)).
    /// </summary>
    internal (long[] Ids, (int Start, int End)[] Offsets) EncodeWithOffsets(string text, int maxLength)
    {
        text = ReplaceUnpairedSurrogates(text);
        var ids = new List<long> { _classify };
        var offsets = new List<(int, int)> { (0, 0) };
        foreach (var (start, end, id) in SplitAdded(text, 0, text.Length, _special))
        {
            if (id is { } specialId)
            {
                ids.Add(specialId);
                offsets.Add((start, end));
                continue;
            }
            var (normalized, alignment) = Normalize(text, start, end);
            foreach (var (pieceStart, pieceEnd, addedId) in SplitAdded(normalized, 0, normalized.Length, _normalizedAdded))
            {
                if (addedId is { } normalizedId)
                {
                    ids.Add(normalizedId);
                    offsets.Add((alignment[pieceStart].Start, alignment[pieceEnd - 1].End));
                    continue;
                }
                foreach (var (wordStart, wordEnd) in PreTokenize(normalized, pieceStart, pieceEnd))
                    EncodeWord(normalized, wordStart, wordEnd, alignment, ids, offsets);
            }
        }
        var kept = Math.Min(ids.Count, Math.Max(1, maxLength - 1));
        var resultLength = kept + 1;
        var resultIds = new long[resultLength];
        var resultOffsets = new (int, int)[resultLength];
        for (var index = 0; index < kept; index++) (resultIds[index], resultOffsets[index]) = (ids[index], offsets[index]);
        (resultIds[^1], resultOffsets[^1]) = (_separator, (0, 0));
        return (resultIds, resultOffsets);
    }

    /// <summary>Sidechat keeps the encoded prefix without adding a separator after truncation.</summary>
    internal long[] EncodePrefix(string text, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        text = ReplaceUnpairedSurrogates(text);
        var ids = new List<long> { _classify };
        if (maxLength == 1) return [.. ids];
        foreach (var (start, end, id) in SplitAdded(text, 0, text.Length, _special))
        {
            if (id is { } specialId)
            {
                ids.Add(specialId);
                if (ids.Count == maxLength) return [.. ids];
                continue;
            }
            var normalized = NormalizePrefix(text, start, end);
            foreach (var (pieceStart, pieceEnd, addedId) in SplitAdded(normalized, 0, normalized.Length, _normalizedAdded))
            {
                if (addedId is { } normalizedId)
                {
                    ids.Add(normalizedId);
                    if (ids.Count == maxLength) return [.. ids];
                    continue;
                }
                foreach (var (wordStart, wordEnd) in PreTokenize(normalized, pieceStart, pieceEnd))
                {
                    EncodePrefixWord(normalized, wordStart, wordEnd, ids, maxLength);
                    if (ids.Count == maxLength) return [.. ids];
                }
            }
        }
        ids.Add(_separator);
        return [.. ids];
    }

    // An unpaired surrogate reads as U+FFFD, as UTF-8 encoding writes it.
    private static string ReplaceUnpairedSurrogates(string text) =>
        text.EnumerateRunes().Aggregate(new StringBuilder(text.Length), (builder, rune) => builder.Append(rune.ToString())).ToString();

    // Leftmost-longest matches of the added tokens in text[start..end]; the pieces between them carry no id.
    private static IEnumerable<(int Start, int End, int? Id)> SplitAdded(string source, int start, int end, AddedToken[] tokens)
    {
        var pieceStart = start;
        var index = start;
        while (index < end)
        {
            AddedToken? best = null;
            foreach (var token in tokens)
                if (token.Content.Length <= end - index && (best is null || token.Content.Length > best.Content.Length)
                    && string.CompareOrdinal(source, index, token.Content, 0, token.Content.Length) == 0)
                    best = token;
            if (best is null)
            {
                index++;
                continue;
            }
            var matchStart = index;
            if (best.LeftStrip)
                while (matchStart > pieceStart && char.IsWhiteSpace(source[matchStart - 1])) matchStart--;
            if (matchStart > pieceStart) yield return (pieceStart, matchStart, null);
            yield return (matchStart, index + best.Content.Length, best.Id);
            index += best.Content.Length;
            pieceStart = index;
        }
        if (pieceStart < end) yield return (pieceStart, end, null);
    }

    // NFC of text[start..end] and, per UTF-16 unit of the result, the original UTF-16 range it is aligned to.
    private static (string Text, (int Start, int End)[] Alignment) Normalize(string text, int start, int end)
    {
        var segment = text[start..end];
        if (segment.IsNormalized(NormalizationForm.FormC))
        {
            var identity = new (int, int)[segment.Length];
            for (var index = 0; index < segment.Length; index++)
            {
                var width = char.IsSurrogatePair(segment, index) ? 2 : 1;
                for (var unit = 0; unit < width; unit++) identity[index + unit] = (start + index, start + index + width);
                index += width - 1;
            }
            return (segment, identity);
        }
        var builder = new StringBuilder(segment.Length);
        var alignment = new List<(int, int)>(segment.Length);
        var elements = StringInfo.GetTextElementEnumerator(segment);
        while (elements.MoveNext())
        {
            var element = (string)elements.Current;
            var elementStart = start + elements.ElementIndex;
            var original = new List<(int, int)>();
            for (var index = 0; index < element.Length; index++)
            {
                var width = char.IsSurrogatePair(element, index) ? 2 : 1;
                original.Add((elementStart + index, elementStart + index + width));
                index += width - 1;
            }
            var composed = element.Normalize(NormalizationForm.FormC);
            var output = 0;
            var count = PythonText.CodePointLength(composed);
            for (var index = 0; index < composed.Length; index++, output++)
            {
                // A composed character takes the first original character's place; marks left over keep their own.
                var source = original[output == 0 ? 0 : Math.Min(original.Count - 1, original.Count - count + output)];
                var width = char.IsSurrogatePair(composed, index) ? 2 : 1;
                builder.Append(composed, index, width);
                for (var unit = 0; unit < width; unit++) alignment.Add(source);
                index += width - 1;
            }
        }
        return (builder.ToString(), [.. alignment]);
    }

    private static string NormalizePrefix(string text, int start, int end)
    {
        var segment = text[start..end];
        if (segment.IsNormalized(NormalizationForm.FormC)) return segment;
        var builder = new StringBuilder(segment.Length);
        var elements = StringInfo.GetTextElementEnumerator(segment);
        while (elements.MoveNext())
            builder.Append(((string)elements.Current).Normalize(NormalizationForm.FormC));
        return builder.ToString();
    }

    private enum Kind { Letter, Number, Space, Other }

    private static Kind KindOf(Rune rune)
    {
        if (Rune.IsWhiteSpace(rune)) return Kind.Space;
        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => Kind.Letter,
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => Kind.Number,
            _ => Kind.Other,
        };
    }

    /// <summary>
    /// GPT-2's pre-tokenization, <c>'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+</c>, by
    /// code point (a .NET regular expression would read a supplementary letter as two surrogates).
    /// </summary>
    private static IEnumerable<(int Start, int End)> PreTokenize(string text, int start, int end)
    {
        var index = start;
        while (index < end)
        {
            var rune = Rune.GetRuneAt(text, index);
            var kind = KindOf(rune);
            if (rune.Value == '\'' && Contraction(text, index + 1, end) is var length and > 0)
            {
                yield return (index, index + 1 + length);
                index += 1 + length;
                continue;
            }
            var next = index + rune.Utf16SequenceLength;
            var nextKind = next < end ? KindOf(Rune.GetRuneAt(text, next)) : (Kind?)null;
            if (kind != Kind.Space || (rune.Value == ' ' && nextKind is Kind.Letter or Kind.Number or Kind.Other))
            {
                // An optional space, then a run of one kind.
                var runKind = kind == Kind.Space ? nextKind!.Value : kind;
                var stop = kind == Kind.Space ? next : index;
                while (stop < end && Rune.GetRuneAt(text, stop) is var current && KindOf(current) == runKind) stop += current.Utf16SequenceLength;
                yield return (index, stop);
                index = stop;
                continue;
            }
            // Whitespace: the run, less its last character when something follows it (that character starts the next
            // word); a single character followed by a word is its own token.
            var runEnd = index;
            var lastStart = index;
            while (runEnd < end && Rune.GetRuneAt(text, runEnd) is var space && Rune.IsWhiteSpace(space))
            {
                lastStart = runEnd;
                runEnd += space.Utf16SequenceLength;
            }
            var take = runEnd == end || lastStart == index ? runEnd : lastStart;
            yield return (index, take);
            index = take;
        }
    }

    private static int Contraction(string text, int index, int end)
    {
        if (index >= end) return 0;
        if (index + 1 < end)
        {
            var two = text.AsSpan(index, 2);
            if (two is "re" or "ve" or "ll") return 2;
        }
        return text[index] is 's' or 't' or 'm' or 'd' ? 1 : 0;
    }

    private void EncodeWord(string text, int start, int end, (int Start, int End)[] alignment, List<long> ids, List<(int, int)> offsets)
    {
        // Each byte as its byte-level character, and the UTF-16 unit of the normalized text it came from.
        var bytes = Encoding.UTF8.GetBytes(text, start, end - start);
        var source = new int[bytes.Length];
        var at = 0;
        for (var index = start; index < end; index++)
        {
            var width = char.IsSurrogatePair(text, index) ? 2 : 1;
            var count = Encoding.UTF8.GetByteCount(text.AsSpan(index, width));
            for (var unit = 0; unit < count; unit++) source[at++] = index;
            index += width - 1;
        }
        var symbols = new List<(string Text, int First, int Last)>(bytes.Length);
        for (var index = 0; index < bytes.Length; index++) symbols.Add((ByteCharacters[bytes[index]].ToString(), index, index));
        while (symbols.Count > 1)
        {
            var best = -1;
            var bestRank = int.MaxValue;
            for (var index = 0; index + 1 < symbols.Count; index++)
                if (_ranks.TryGetValue((symbols[index].Text, symbols[index + 1].Text), out var rank) && rank < bestRank)
                    (best, bestRank) = (index, rank);
            if (best < 0) break;
            symbols[best] = (symbols[best].Text + symbols[best + 1].Text, symbols[best].First, symbols[best + 1].Last);
            symbols.RemoveAt(best + 1);
        }
        foreach (var symbol in symbols)
        {
            if (!_vocabulary.TryGetValue(symbol.Text, out var id))
                throw new InvalidDataException("A byte-level token is missing from the Ettin vocabulary.");
            ids.Add(id);
            offsets.Add((alignment[source[symbol.First]].Start, alignment[source[symbol.Last]].End));
        }
    }

    private void EncodePrefixWord(string text, int start, int end, List<long> ids, int maxLength)
    {
        var bytes = Encoding.UTF8.GetBytes(text, start, end - start);
        // A short piece has bounded scan costs. Use the queue for pieces large enough to make repeated scans expensive.
        if (bytes.Length >= LongWordByteLength)
        {
            EncodeLongWord(bytes, ids, maxLength);
            return;
        }
        var symbols = new List<string>(bytes.Length);
        foreach (var value in bytes) symbols.Add(ByteSymbols[value]);
        while (symbols.Count > 1)
        {
            var best = -1;
            var bestRank = int.MaxValue;
            for (var index = 0; index + 1 < symbols.Count; index++)
                if (_ranks.TryGetValue((symbols[index], symbols[index + 1]), out var rank) && rank < bestRank)
                    (best, bestRank) = (index, rank);
            if (best < 0) break;
            symbols[best] += symbols[best + 1];
            symbols.RemoveAt(best + 1);
        }
        foreach (var symbol in symbols)
        {
            if (!_vocabulary.TryGetValue(symbol, out var id))
                throw new InvalidDataException("A byte-level token is missing from the Ettin vocabulary.");
            ids.Add(id);
            if (ids.Count == maxLength) return;
        }
    }

    private void EncodeLongWord(byte[] bytes, List<long> ids, int maxLength)
    {
        var symbols = new string[bytes.Length];
        var previous = new int[bytes.Length];
        var next = new int[bytes.Length];
        for (var index = 0; index < bytes.Length; index++)
        {
            symbols[index] = ByteSymbols[bytes[index]];
            previous[index] = index - 1;
            next[index] = index + 1 < bytes.Length ? index + 1 : -1;
        }

        // The original scan chooses the lowest rank, breaking ties by the leftmost remaining symbol.
        // Byte indexes retain that ordering because each merge retains its left node.
        var queue = new PriorityQueue<(int Left, int Right), (int Rank, int Left)>(bytes.Length);
        for (var index = 0; index + 1 < bytes.Length; index++) EnqueuePair(index);
        while (queue.TryDequeue(out var pair, out var priority))
        {
            var (left, right) = pair;
            if (next[left] != right || !_ranks.TryGetValue((symbols[left], symbols[right]), out var rank) || rank != priority.Rank)
                continue;

            symbols[left] += symbols[right];
            var following = next[right];
            next[left] = following;
            if (following >= 0) previous[following] = left;
            next[right] = -1;

            // No other adjacent pair changed. Queue entries for affected pairs validate current adjacency and rank on pop.
            if (previous[left] >= 0) EnqueuePair(previous[left]);
            EnqueuePair(left);
        }

        for (var index = 0; index >= 0; index = next[index])
        {
            if (!_vocabulary.TryGetValue(symbols[index], out var id))
                throw new InvalidDataException("A byte-level token is missing from the Ettin vocabulary.");
            ids.Add(id);
            if (ids.Count == maxLength) return;
        }

        void EnqueuePair(int left)
        {
            var right = next[left];
            if (right >= 0 && _ranks.TryGetValue((symbols[left], symbols[right]), out var rank))
                queue.Enqueue((left, right), (rank, left));
        }
    }

    // GPT-2's printable stand-in for each byte.
    private static char[] BuildByteCharacters()
    {
        var characters = new char[256];
        var extra = 0;
        for (var value = 0; value < 256; value++)
        {
            var printable = value is >= '!' and <= '~' or >= 0xA1 and <= 0xAC or >= 0xAE and <= 0xFF;
            characters[value] = printable ? (char)value : (char)(256 + extra++);
        }
        return characters;
    }
}
