using System.Text;
using System.Text.Json;

// A provider can return a tool call as plain assistant text. Its server-side
// parser rejected the markup (TensorFold keeps "a malformed or unoffered call" as
// content, for example after a repeated <tool_call> opener), so the turn ends with
// content, no structured call and finish_reason stop. Persisting that text as the
// run's successful answer silently stops the agent mid-task.
//
// Detection is structural: after trimming, the reply ends with native envelopes inside
// <tool_call> tags — Qwen XML (<function=NAME> followed only by
// <parameter=...>...</parameter> blocks) or the JSON {"name":...,"arguments":...}
// object — or with DeepSeek's DSML block (DsmlToolCallBlock). Prose may come before it: a
// model says what it is about to do, and an unclosed quote, backtick or code fence there
// is a known reason for a server to leave a real call as text. Markup that anything
// follows, such as a closing code fence, is an example in an answer.
//
// What the markup says does not decide whether it is a call: a tool that does not exist
// (the reason many servers leave a call as text) and markup too broken to read are no
// answer for the user either. They only change what the correction says.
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
    internal const string BrokenMarkup = "broken markup";

    private const string Opener = "<tool_call>";
    private const string Closer = "</tool_call>";
    private const string FunctionOpener = "<function=";
    private const string FunctionCloser = "</function>";
    private const string ParameterOpener = "<parameter=";
    private const string ParameterCloser = "</parameter>";

    // ToolNames are canonical advertised names (never model text), in first-seen
    // order without duplicates; Defects are the fixed structural descriptions above.
    // EnvelopeCount is the number of calls: a DSML block has one per invoke.
    // UnknownTool is the first name that is no advertised tool, as the model wrote it but on one line and no longer than a
    // tool's name can be; the names after it are not read.
    internal sealed record Detection(int EnvelopeCount, IReadOnlyList<string> ToolNames, IReadOnlyList<string> Defects,
        bool Dsml = false, string? UnknownTool = null);

    internal static Detection? Detect(string? content, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        ArgumentNullException.ThrowIfNull(advertised);
        if (string.IsNullOrWhiteSpace(content)) return null;
        var text = content.AsSpan().Trim();
        return DetectEnvelopes(text, advertised) ?? DetectDsml(text, advertised);
    }

    private static Detection? DetectDsml(ReadOnlySpan<char> text, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        if (DsmlToolCallBlock.Read(text) is { } block)
            return Named(block.ToolNames, block.MissingCloser ? [MissingDsmlCloser] : [], advertised, dsml: true);
        return DsmlToolCallBlock.IsBrokenCall(text) ? new(1, [], [BrokenMarkup], Dsml: true) : null;
    }

    private static Detection? DetectEnvelopes(ReadOnlySpan<char> text, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        var names = new List<string>();
        var defects = new List<string>();
        if (text.StartsWith(Opener, StringComparison.Ordinal) || text.StartsWith(FunctionOpener, StringComparison.Ordinal))
        {
            if (ReadEnvelopes(text, names, defects)) return Named(names, defects, advertised, dsml: false);
            return IsBrokenEnvelope(text) ? new(1, [], [BrokenMarkup]) : null;
        }
        // After prose: from the first opener, or from the last when the prose names or shows one before the call.
        var last = text.LastIndexOf(Opener, StringComparison.Ordinal);
        if (last < 0) return null;
        foreach (var start in (ReadOnlySpan<int>)[text.IndexOf(Opener, StringComparison.Ordinal), last])
        {
            names.Clear();
            defects.Clear();
            if (ReadEnvelopes(text[start..], names, defects)) return Named(names, defects, advertised, dsml: false);
        }
        return IsBrokenLastEnvelope(text[last..]) ? new(1, [], [BrokenMarkup]) : null;
    }

    // Its first closer ends the reply, and markup or JSON follows its opener: "between <tool_call> and </tool_call>" is a sentence.
    private static bool IsBrokenLastEnvelope(ReadOnlySpan<char> envelope)
    {
        var position = Opener.Length;
        SkipWhitespace(envelope, ref position);
        var closer = envelope.IndexOf(Closer, StringComparison.Ordinal);
        if (closer <= position || envelope[position] is not ('<' or '{')) return false;
        SkipRepeated(envelope, ref closer, Closer);
        return closer == envelope.Length;
    }

    private static Detection Named(IReadOnlyList<string> written, IReadOnlyList<string> defects,
        IReadOnlyList<HarnessToolDefinition> advertised, bool dsml)
    {
        var names = new List<string>();
        string? unknown = null;
        foreach (var name in written)
        {
            if (AdvertisedName(name, advertised) is not { } canonical)
            {
                unknown = TextBounds.BoundDiagnostic(name, HarnessProviderLimits.MaxToolNameLength).ReplaceLineEndings(" ");
                break;
            }
            AddOnce(names, canonical);
        }
        return new(written.Count, names, defects, dsml, unknown);
    }

    // Only envelopes, but not ones that can be read: up to a closing tag that ends the reply, or cut off before any.
    private static bool IsBrokenEnvelope(ReadOnlySpan<char> text)
    {
        if (text.EndsWith(Closer, StringComparison.Ordinal)) return true;
        // Qwen's coder models can leave the opener out (vLLM's parser for them allows it). Then only a whole call counts.
        if (!text.StartsWith(Opener, StringComparison.Ordinal)) return text.EndsWith(FunctionCloser, StringComparison.Ordinal);
        var position = 0;
        SkipRepeated(text, ref position, Opener);
        // "<tool_call> is the tag …" is a sentence.
        return position == text.Length || text[position] is '<' or '{' && !text.Contains(Closer, StringComparison.Ordinal);
    }

    // One name per envelope, as the model wrote it. False when anything in the reply is not part of a whole envelope.
    private static bool ReadEnvelopes(ReadOnlySpan<char> text, List<string> names, List<string> defects)
    {
        var position = 0;
        var utf8 = default(Utf8Cursor);
        while (position < text.Length)
        {
            var openers = SkipRepeated(text, ref position, Opener);
            if (openers == 0 || position >= text.Length) return false;
            var name = text[position] == '{'
                ? ReadJsonCall(text, ref position, ref utf8)
                : ReadXmlCall(text, ref position);
            if (name is null) return false;
            SkipWhitespace(text, ref position);
            var closers = SkipRepeated(text, ref position, Closer);
            // Only the final envelope may lack its closer; anything else is prose.
            if (closers == 0 && position < text.Length) return false;
            names.Add(name);
            if (openers > 1) AddOnce(defects, RepeatedOpener);
            if (closers > 1) AddOnce(defects, RepeatedCloser);
            if (closers == 0) AddOnce(defects, MissingCloser);
        }
        return true;
    }

    // The model-facing notice. It names the tool(s) and the recognized defect but
    // never echoes arguments, which may carry untrusted or bulky text. The name of a tool that does not exist is
    // answered as in a structured call (ToolCallNormalizer.UnknownToolAdvice). It follows the
    // reply (see RunWorker.PersistNonterminalReplyAsync).
    // Only a model that writes <tool_call> envelopes is told how many to write.
    // plainly: the model keeps doing it, so it is told in one sentence each what not to do and what to do. Neither text
    // depends on how often it was sent.
    // cut: the reply reached the output limit.
    internal static string Correction(Detection detection, IReadOnlyList<HarnessToolDefinition> advertised, bool plainly = false, bool cut = false)
    {
        ArgumentNullException.ThrowIfNull(detection);
        ArgumentNullException.ThrowIfNull(advertised);
        var name = detection.ToolNames.Count > 0 ? detection.ToolNames[0] : null;
        var example = advertised.FirstOrDefault(tool => tool.Name == name) is { } tool ? BadToolCalls.Example(tool) : null;
        var correct = cut ? "The reply was cut off at the output token limit. " + BadToolCalls.WriteLess + " "
            : detection.UnknownTool is { } unknown
            ? ToolCallNormalizer.UnknownToolAdvice(unknown, ToolCallNormalizer.ResolveName(unknown, advertised)) + " "
            : example is null ? "" : $"A correct call to `{name}` has arguments like {example}. ";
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
        var names = detection.ToolNames.Select(name => $"`{name}`");
        if (detection.UnknownTool is { } unknown) names = names.Append($"the unknown tool '{unknown}'");
        var listed = string.Join(", ", names);
        return (detection.EnvelopeCount, listed.Length) switch
        {
            (1, 0) => "a tool call",
            (1, _) => detection.UnknownTool is null ? $"a call to the {listed} tool" : $"a call to {listed}",
            (var count, _) => $"{count} tool calls ({listed})"
        };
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
