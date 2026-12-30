using System.Text;
using System.Text.Json;

// A provider can return a tool call as plain assistant text. Its server-side
// parser rejected the markup (TensorFold keeps "a malformed or unoffered call" as
// content, for example after a repeated <tool_call> opener), so the turn ends with
// content, no structured call and finish_reason stop. Persisting that text as the
// run's successful answer silently stops the agent mid-task.
//
// Detection is structural and narrow: after trimming, the whole reply must consist
// of one or more native envelopes inside <tool_call> tags — Qwen XML
// (<function=NAME> followed only by <parameter=...>...</parameter> blocks) or the
// JSON {"name":...,"arguments":...} object — and every envelope must name a tool
// advertised to this run (exactly, or as its unique near-miss). Only repeated
// openers/closers and a missing final closer are tolerated. Prose, code fences,
// any other text or an unknown name leave the reply an ordinary answer.
//
// DeepSeek's DSML block (DsmlToolCallBlock) is recognized as well, under the same
// rule for names. Prose may come before it, because an unclosed quote, backtick or
// code fence in that prose is a known reason for a server to leave a real call as
// text; a block that anything follows, such as a closing fence, stays an answer.
//
// A detected call is never executed. Assistant text can echo tool-call markup from
// untrusted web or tool content, so executing it would add a second, unvalidated
// instruction channel beside the provider's structured tool calls. The run worker
// instead keeps the reply, returns a bounded correction (see Correction) and counts
// it as a call that cannot run (BadToolCalls).
internal static class TextualToolCall
{
    internal const string RepeatedOpener = "a repeated <tool_call> opener";
    internal const string RepeatedCloser = "a repeated </tool_call> closer";
    internal const string MissingCloser = "a missing </tool_call> closer";
    internal const string MissingDsmlCloser = "a missing closing DSML calls tag";

    private const string Opener = "<tool_call>";
    private const string Closer = "</tool_call>";
    private const string FunctionOpener = "<function=";
    private const string FunctionCloser = "</function>";
    private const string ParameterOpener = "<parameter=";
    private const string ParameterCloser = "</parameter>";

    // ToolNames are canonical advertised names (never model text), in first-seen
    // order without duplicates; Defects are the fixed structural descriptions above.
    // EnvelopeCount is the number of calls: a DSML block has one per invoke.
    internal sealed record Detection(int EnvelopeCount, IReadOnlyList<string> ToolNames, IReadOnlyList<string> Defects,
        bool Dsml = false);

    internal static Detection? Detect(string? content, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        ArgumentNullException.ThrowIfNull(advertised);
        if (string.IsNullOrWhiteSpace(content)) return null;
        var text = content.AsSpan().Trim();
        return DetectEnvelopes(text, advertised) ?? DetectDsml(text, advertised);
    }

    private static Detection? DetectDsml(ReadOnlySpan<char> text, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        if (DsmlToolCallBlock.Read(text) is not { } block) return null;
        var names = new List<string>();
        foreach (var name in block.ToolNames)
        {
            // The one place that holds DSML to advertised names, as every envelope is.
            if (AdvertisedName(name, advertised) is not { } canonical) return null;
            AddOnce(names, canonical);
        }
        return new(block.ToolNames.Count, names, block.MissingCloser ? [MissingDsmlCloser] : [], Dsml: true);
    }

    private static Detection? DetectEnvelopes(ReadOnlySpan<char> text, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        var position = 0;
        var envelopes = 0;
        var names = new List<string>();
        var defects = new List<string>();
        var utf8 = default(Utf8Cursor);
        while (position < text.Length)
        {
            var openers = SkipRepeated(text, ref position, Opener);
            if (openers == 0 || position >= text.Length) return null;
            var name = text[position] == '{'
                ? ReadJsonCall(text, ref position, ref utf8)
                : ReadXmlCall(text, ref position);
            if (name is null || AdvertisedName(name, advertised) is not { } canonical) return null;
            SkipWhitespace(text, ref position);
            var closers = SkipRepeated(text, ref position, Closer);
            // Only the final envelope may lack its closer; anything else is prose.
            if (closers == 0 && position < text.Length) return null;
            envelopes++;
            if (!names.Contains(canonical, StringComparer.Ordinal)) names.Add(canonical);
            if (openers > 1) AddOnce(defects, RepeatedOpener);
            if (closers > 1) AddOnce(defects, RepeatedCloser);
            if (closers == 0) AddOnce(defects, MissingCloser);
        }
        return envelopes == 0 ? null : new(envelopes, names, defects);
    }

    // The model-facing notice. It names the tool(s) and the recognized defect but
    // never echoes arguments, which may carry untrusted or bulky text. It follows the
    // reply (see RunWorker.PersistNonterminalReplyAsync).
    // Only a model that writes <tool_call> envelopes is told how many to write.
    // plainly: the model keeps doing it, so it is told in one sentence each what not to do and what to do. Neither text
    // depends on how often it was sent.
    internal static string Correction(Detection detection, IReadOnlyList<HarnessToolDefinition> advertised, bool plainly = false)
    {
        ArgumentNullException.ThrowIfNull(detection);
        ArgumentNullException.ThrowIfNull(advertised);
        var name = detection.ToolNames[0];
        var example = advertised.FirstOrDefault(tool => tool.Name == name) is { } tool ? BadToolCalls.Example(tool) : null;
        var correct = example is null ? "" : $"A correct call to `{name}` has arguments like {example}. ";
        if (plainly)
            return "[Harness runtime correction] Your last replies tried to call tools, and none of those calls ran. The last one was " +
                   Calls(detection) + " written as plain text " + DefectClause(detection) +
                   ". Do not write a tool call into your answer: no tags, no code block, no JSON. Make the call with the tool interface. " +
                   correct + "If you cannot make the call, answer the user in plain words.";
        return "[Harness runtime correction] An assistant reply in this turn contained " + Calls(detection) +
               " written as plain text " + DefectClause(detection) +
               ". It was not delivered as a structured tool call, so Harness executed nothing from it. " +
               "To run a tool, call it again through the tool interface" +
               (detection.Dsml ? "" : " with exactly one <tool_call> envelope per call (one opener and one closer)") +
               ". " + correct + "If you need no tool, answer normally.";
    }

    // What the run's failure says after BadToolCalls.Limit replies.
    internal static string Problem(Detection detection)
    {
        ArgumentNullException.ThrowIfNull(detection);
        return $"{Calls(detection)} was written as plain text {DefectClause(detection)}.";
    }

    private static string Calls(Detection detection)
    {
        var names = string.Join(", ", detection.ToolNames.Select(name => $"`{name}`"));
        return detection.EnvelopeCount == 1
            ? $"a call to the {names} tool"
            : $"{detection.EnvelopeCount} tool calls ({names})";
    }

    private static string DefectClause(Detection detection) => detection.Defects.Count switch
    {
        0 => "that the provider did not parse",
        1 => "with " + detection.Defects[0],
        _ => "with " + string.Join(", ", detection.Defects.Take(detection.Defects.Count - 1)) +
             " and " + detection.Defects[^1]
    };

    private static string? AdvertisedName(string name, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        if (name.Length > HarnessProviderLimits.MaxToolNameLength) return null;
        // The normalizer resolves exact names (including known tools outside this
        // role) and unique near misses within the advertised catalog; only a tool
        // this run actually advertises counts.
        var resolution = ToolCallNormalizer.ResolveName(name, advertised);
        return resolution.Match is ToolCallNormalizer.NameMatch.Exact or ToolCallNormalizer.NameMatch.NearMiss
               && resolution.Tool is { } tool
               && advertised.Any(candidate => string.Equals(candidate.Name, tool.Name, StringComparison.Ordinal))
            ? tool.Name
            : null;
    }

    // <function=NAME> ws (<parameter=KEY>VALUE</parameter> ws)* </function>, with
    // NAME/KEY free of whitespace and angle brackets as in Qwen's template parsers.
    private static string? ReadXmlCall(ReadOnlySpan<char> text, ref int position)
    {
        if (!text[position..].StartsWith(FunctionOpener, StringComparison.Ordinal)) return null;
        position += FunctionOpener.Length;
        if (ReadTagName(text, ref position) is not { } name) return null;
        SkipWhitespace(text, ref position);
        while (text[position..].StartsWith(ParameterOpener, StringComparison.Ordinal))
        {
            position += ParameterOpener.Length;
            if (ReadTagName(text, ref position) is null) return null;
            var valueLength = text[position..].IndexOf(ParameterCloser, StringComparison.Ordinal);
            if (valueLength < 0) return null;
            position += valueLength + ParameterCloser.Length;
            SkipWhitespace(text, ref position);
        }
        if (!text[position..].StartsWith(FunctionCloser, StringComparison.Ordinal)) return null;
        position += FunctionCloser.Length;
        return name;
    }

    private static string? ReadTagName(ReadOnlySpan<char> text, ref int position)
    {
        var length = text[position..].IndexOf('>');
        if (length <= 0) return null;
        var name = text.Slice(position, length);
        foreach (var character in name)
            if (char.IsWhiteSpace(character) || character == '<') return null;
        position += length + 1;
        return name.ToString();
    }

    // The reply is encoded once; Offset is the UTF-8 offset of character Chars.
    // Scan positions only advance and always sit on ASCII markup, so the cursor
    // moves forward incrementally and the whole detection stays linear.
    private struct Utf8Cursor
    {
        internal byte[]? Bytes;
        internal int Chars;
        internal int Offset;
    }

    // One JSON object with exactly a string "name" and an object/string "arguments".
    private static string? ReadJsonCall(ReadOnlySpan<char> text, ref int position, ref Utf8Cursor utf8)
    {
        if (utf8.Bytes is null)
        {
            utf8.Bytes = new byte[Encoding.UTF8.GetByteCount(text)];
            Encoding.UTF8.GetBytes(text, utf8.Bytes);
        }
        utf8.Offset += Encoding.UTF8.GetByteCount(text[utf8.Chars..position]);
        utf8.Chars = position;
        var reader = new Utf8JsonReader(utf8.Bytes.AsSpan(utf8.Offset), new JsonReaderOptions { MaxDepth = 64 });
        string? name = null;
        var hasArguments = false;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var property = ReadJsonText(ref reader);
                if (!reader.Read()) return null;
                if (property == "name" && name is null && reader.TokenType == JsonTokenType.String)
                    name = ReadJsonText(ref reader);
                else if (property == "arguments" && !hasArguments
                         && reader.TokenType is JsonTokenType.StartObject or JsonTokenType.String)
                {
                    hasArguments = true;
                    reader.Skip();
                }
                else return null;
            }
            if (reader.TokenType != JsonTokenType.EndObject || string.IsNullOrWhiteSpace(name) || !hasArguments)
                return null;
        }
        catch (JsonException)
        {
            return null;
        }
        // The object ends on an ASCII '}', so the consumed bytes decode to whole chars.
        var consumed = checked((int)reader.BytesConsumed);
        position += Encoding.UTF8.GetCharCount(utf8.Bytes, utf8.Offset, consumed);
        utf8.Offset += consumed;
        utf8.Chars = position;
        return name;
    }

    private static string? ReadJsonText(ref Utf8JsonReader reader)
    {
        try { return reader.GetString(); }
        catch (InvalidOperationException failure)
        {
            // Escaped malformed Unicode can fail only when decoded. It is an
            // unrecognized text envelope, never a reason to execute or fail a run.
            throw new JsonException("Textual tool envelope contains invalid JSON text.", failure);
        }
    }

    private static int SkipRepeated(ReadOnlySpan<char> text, ref int position, string tag)
    {
        var count = 0;
        while (text[position..].StartsWith(tag, StringComparison.Ordinal))
        {
            position += tag.Length;
            count++;
            SkipWhitespace(text, ref position);
        }
        return count;
    }

    private static void SkipWhitespace(ReadOnlySpan<char> text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
    }

    private static void AddOnce(List<string> values, string value)
    {
        if (!values.Contains(value, StringComparer.Ordinal)) values.Add(value);
    }
}
