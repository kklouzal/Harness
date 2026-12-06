// Adapted from Pipecat Sidechat's pinned BSD-2-Clause conversation feature builder.
// Copyright (c) 2024–2026, Daily. See SidechatModel/NOTICE.md.

using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;

internal static class VoiceSidechatFeatures
{
    internal const string InputVersion = "sidechat-tt-0.1";
    private static readonly string[] DeviceWords = ["siri", "ok google", "hey google", "alexa", "cortana", "hey tv", "ok car"];
    private static readonly Regex AgentRole = new(@"\b(?:assistant|ai|bot)\b", RegexOptions.CultureInvariant);
    private static readonly Regex SecondPerson = new(@"\byou(?:r|rs|'re|'ll|'ve|'d)?\b", RegexOptions.CultureInvariant);
    private static readonly Regex OpenCall = new(@"\b(?:anyone|anybody|someone|somebody|everyone|everybody|you guys|you all|y'all)\b", RegexOptions.CultureInvariant);
    private static readonly Regex LeadingName = new(@"^\W*(?:hey |ok |okay |oh |so |right |well )?([A-Z][a-z]+)\s*[,!?]", RegexOptions.CultureInvariant);
    // Without the nonbacktracking engine, the two whitespace runs can repeatedly split an almost matching suffix.
    private static readonly Regex TrailingName = new(@",\s*([A-Z][a-z]+)\s*[?.!]*\s*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string HistoryText(string agent, IReadOnlyList<VoiceSidechatLine> history, int start)
    {
        var speakers = new Dictionary<string, int>(StringComparer.Ordinal);
        var text = new StringBuilder("agent: ").Append(agent).Append('\n');
        if (start == history.Count)
            return text.Append("(start of the conversation)").ToString();
        for (var index = start; index < history.Count; index++)
        {
            if (index != start) text.Append('\n');
            var line = history[index];
            if (line.Role == "agent") text.Append("[agent] ");
            else
            {
                if (!speakers.TryGetValue(line.Speaker, out var position))
                    speakers.Add(line.Speaker, position = speakers.Count + 1);
                text.Append("[p").Append(position.ToString(CultureInfo.InvariantCulture)).Append("] ");
            }
            text.Append(line.Text);
        }
        return text.ToString();
    }

    internal static string LineText(VoiceSidechatRequest request, int start)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var speakerTag = "new";
        for (var index = start; index < request.History.Count; index++)
        {
            var line = request.History[index];
            if (line.Role == "agent") continue;
            seen.Add(line.Speaker);
            if (line.Speaker == request.Speaker)
            {
                speakerTag = "p" + seen.Count.ToString(CultureInfo.InvariantCulture);
                break;
            }
        }
        return $"agent: {request.Agent}\n>> [{speakerTag}] {request.Utterance}";
    }

    internal static float[] Numbers(VoiceSidechatRequest request, int start)
    {
        var lastAgent = -1;
        var lastHuman = -1;
        bool? partner = null;
        var ownCount = 0;
        var agentCount = 0;
        var others = new HashSet<string>(StringComparer.Ordinal);
        for (var index = start; index < request.History.Count; index++)
        {
            var line = request.History[index];
            if (line.Role == "agent")
            {
                lastAgent = index;
                agentCount++;
                partner = lastHuman < 0 ? null : request.History[lastHuman].Speaker == request.Speaker;
            }
            else
            {
                lastHuman = index;
                if (line.Speaker == request.Speaker) ownCount++;
                else others.Add(line.Speaker);
            }
        }

        var since = lastAgent < 0 ? -1 : request.History.Count - 1 - lastAgent;
        var asked = lastAgent >= 0 && PythonText.RightStrip(request.History[lastAgent].Text).EndsWith('?');
        var speakerLast = lastHuman >= 0 && lastHuman > lastAgent && request.History[lastHuman].Speaker == request.Speaker;
        var text = request.Utterance;
        var calls = AgentCalls(request.Agent, text);
        var words = RegexText(text, fold: true);
        var names = RegexText(text, fold: false);
        var leading = LeadingName.Match(names);
        var trailing = TrailingName.Match(names);
        var lower = PythonText.Lower(text);
        return
        [
            Flag(since == 0), Flag(since == 1), Flag(since == 2), Flag(since >= 3), Flag(since < 0),
            Flag(asked), Flag(partner == true), Flag(partner == false), Flag(partner is null),
            Flag(speakerLast), ownCount / 8f, agentCount / 8f, Math.Min(others.Count, 5) / 5f,
            (request.History.Count - start) / 8f,
            // Speech over the agent is unknown. Voice receipts identify their speaker.
            0, 0, 1, 1, Flag(request.OtherPeople is { Count: > 0 }),
            Flag(calls.Any), Flag(calls.First), Flag(calls.Last),
            Flag(AgentRole.IsMatch(words)), Flag(DeviceWords.Any(word => lower.Contains(word, StringComparison.Ordinal))),
            Flag(text.Contains('?')), Flag(SecondPerson.IsMatch(words)), Flag(OpenCall.IsMatch(words)),
            CountWords(text) / 30f,
            Flag(request.OtherPeople?.Any(name => FindWholeName(text, name, 0) >= 0) == true),
            Flag(leading.Success && leading.Groups[1].Value != request.Agent),
            Flag(trailing.Success && trailing.Groups[1].Value != request.Agent),
        ];
    }

    private static float Flag(bool value) => value ? 1 : 0;

    private static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            var word = !PythonText.IsSpace(ch);
            if (word && !inWord && ++count == 30) break;
            inWord = word;
        }
        return count;
    }

    private static (bool Any, bool First, bool Last) AgentCalls(string name, string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var any = false;
        var first = false;
        var last = false;
        var trimmed = text.AsSpan().TrimEnd(" ?.!,");
        for (var start = 0; (start = FindWholeName(text, name, start)) >= 0;)
        {
            var end = start + name.Length;
            any = true;
            first |= WithinCodePoints(text.AsSpan(0, start), 12);
            last |= end >= trimmed.Length || WithinCodePoints(trimmed[end..], 2);
            start = end;
        }
        return (any, first, last);
    }

    // Match Pipecat's ordinal literal and Python word boundaries for native names.
    private static int FindWholeName(string text, string name, int from)
    {
        if (name.Length == 0) return -1;
        for (var start = from; (start = text.IndexOf(name, start, StringComparison.Ordinal)) >= 0; start++)
        {
            var end = start + name.Length;
            var before = start > 0 && Rune.DecodeLastFromUtf16(text.AsSpan(0, start), out var left, out _) == System.Buffers.OperationStatus.Done && IsWord(left);
            var after = end < text.Length && Rune.DecodeFromUtf16(text.AsSpan(end), out var right, out _) == System.Buffers.OperationStatus.Done && IsWord(right);
            if (!before && !after) return start;
        }
        return -1;
    }

    private static bool WithinCodePoints(ReadOnlySpan<char> text, int maximum)
    {
        foreach (var _ in text.EnumerateRunes())
            if (--maximum < 0) return false;
        return true;
    }

    // The cue patterns contain ASCII literals. Project Unicode word/nonword and whitespace membership without
    // letting .NET's UTF-16 regex split a supplementary letter or treat a combining mark as a word character.
    // Python's IGNORECASE on an ASCII literal also recognizes dotted/dotless I, long s and the Kelvin sign.
    private static string RegexText(string text, bool fold)
    {
        var projection = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.Value;
            projection.Append(value switch
            {
                >= 'A' and <= 'Z' when fold => (char)(value + 32),
                0x130 or 0x131 when fold => 'i',
                0x17f when fold => 's',
                0x212a when fold => 'k',
                >= 0x1c and <= 0x1f => '\v',
                <= 127 => (char)value,
                _ when Rune.IsWhiteSpace(rune) => '\v',
                _ when IsWord(rune) => '0',
                _ => '#',
            });
        }
        return projection.ToString();
    }

    private static bool IsWord(Rune rune) => Rune.IsLetterOrDigit(rune) || rune.Value == '_'
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
}
