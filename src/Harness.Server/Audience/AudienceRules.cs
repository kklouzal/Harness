using System.Text.RegularExpressions;

/// <summary>
/// The Audience rules engine, guide 0.3 (rc2.1's <c>runtime/harness/addressee/rules.py</c> and <c>evidence.py</c>), ported
/// line for line: word matching (a name used as a call, group and room words, descriptions) and the rules of evidence.
/// The model reads its outputs as features (<see cref="AudienceFeatures"/>), so any difference from the reference changes
/// the model's answer; tests/Harness.Server.Tests/AudienceParityTests.cs holds it to golden vectors from the reference.
/// Python's regular expression semantics are kept where they differ from .NET's (<see cref="PythonText"/>). Requests
/// carry no spatial facts and the player always speaks (<see cref="AudienceRequest"/>), so the branches that read facts
/// or a character speaker are the ones the reference takes when those are unknown.
/// </summary>
internal static class AudienceRules
{
    internal const string Call = "call";
    internal const string Mention = "mention";

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string B = PythonText.StartBoundary;
    private const string E = PythonText.EndBoundary;
    private const string S = PythonText.Space;

    private static readonly HashSet<string> Stop = [.. """
        a an the of and or to in on at by with from for as is are was were be been it its this that these those
        there here you your yours you're ya ye u i me my mine we us our he him his she her hers they them their one ones who what
        which where when how why do does did not no yes so but if then than just very too some any all also over up down out
        into onto off about around near next behind front back side left right old new big small little bit lot
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    // Guide 0.3's group words (0.2's "anyone" and the like are room words).
    private static readonly Regex Group = new(B + @"(everyone|everybody|all of you|you all|y'?all|you lot|you people|you guys|guys|folks|lads|gents|"
        + @"listen up|listen to me|gather round|(morning|evening|afternoon|hello|hi|hey|night),? all)" + E, Options);

    private const string Any = "(?:anyone|anybody|someone|somebody|any ?one)";
    private const string Intro = @"(?:(?:hey|oi|right|ok|okay|so|well|now|um|uh|er|listen|look|please|excuse me|sorry|quick question)[\s\x1C-\x1F,!.]+)*";

    // Rule 2b: a question or request to whoever can hear.
    private static readonly Regex Room = new(
        @"(?:^|[.!?;:]" + S + "*)" + Intro + Any + E
        + "|" + B + @"(?:does|did|do|has|have|had|is|was|are|were|can|ca|could|will|wo|would|might|may|should|shall)(?:n['’]?t)?" + S + "+" + Any + E
        + "|" + B + "is there" + S + "+" + Any + E
        + "|" + B + "(?:any|which|whichever|either|one) of you" + E + "|" + B + "among you" + E
        + "|" + B + "who" + S + @"*(?:here|among|else|knows|saw|heard|wants|fancies|needs|can|could|will|would|['’]ll|['’]d|has (?:got|seen|been)|"
        + @"(?:['’]s|is|has) (?:got|seen|been|coming|going|heading|up for|ready|willing|interested|buying)|got)" + E, Options);

    private static readonly Regex Pair = new(B + "(you two|both of you|you both|the pair of you|the two of you)" + E, Options);

    // Rule 5: simple, harmless lines.
    private static readonly Regex Simple = new(B + @"(hello|hi|hiya|hey there|hey|howdy|greetings|good (morning|afternoon|evening|day|night)|morning|evening|"
        + @"afternoon|well met|ahoy|yo|g'?day|what'?s up|who are you|what'?s your name|what is your name|who'?s this|"
        + @"what is this place|what'?s this place|where am i|where'?s|where is|what do you (do|sell|have|want|need)|how much|"
        + @"can you help|could you help|can i ask|excuse me|pardon|how are you|how'?s it going|how do you do|"
        + @"(nice|pleased|good) to meet|what'?s going on|what happened|any news|what'?s new|got a (minute|moment|sec)|"
        + @"do you know|have you seen|can i (buy|get|have)|i'?d like|thanks|thank you|cheers|much obliged|goodbye|bye|"
        + @"see you|farewell|take care|nice (weather|day|place)|(is|are) " + PythonText.Word + "+ (around|here|about|in))" + E, Options);

    // Rule 4: words that give a line consequences.
    private static readonly Regex Hostile = new(B + @"(idiot|moron|fool|stupid|dumb|useless|worthless|pathetic|scum|bastard|damn|shut up|get out|go away|"
        + @"piss|crap|ugly|loser|coward|liar|lied|lying|thief|stole|steal|kill|gut|hurt|smash|break your|fuck|shit|"
        + @"wanker|git|prat|twit|clown|filthy|disgusting|stink|lazy|move it|out of my way|hate|rat|pig|wretch)" + E, Options);

    // Rule 5: lines that open an exchange.
    private static readonly Regex Opener = new(B + @"(hello|hi|hiya|hey there|hey|howdy|greetings|good (morning|afternoon|evening|day)|well met|ahoy|g'?day|"
        + @"who are you|who'?s this|what'?s your name|what is your name|(nice|pleased|good) to meet|excuse me|pardon me|"
        + @"sorry to bother|got a (minute|moment|sec)|have you got a (minute|moment))" + E, Options);

    private static readonly Regex WordPattern = new("[a-z0-9']+", RegexOptions.CultureInvariant);
    // The live rule's reading of a name with letters outside a-z (ChannelAgentNameMatcher.Classify).
    private static readonly Regex UnicodeWordPattern = new(@"[\p{L}\p{N}']+", RegexOptions.CultureInvariant);

    // Words that may come before a name that calls someone.
    private static readonly HashSet<string> Lead = [.. """
        hey oi hi hello excuse me sorry right ok okay well listen look yo ah um uh so and now please thanks thank you
        dear good morning evening afternoon night sir madam ma'am miss mister oh
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    private static readonly Regex Neighbour = new(B + "(talking to|talking with|chatting with|chatting to|speaking to|speaking with|sitting with|standing with|"
        + "next to|beside|with)" + S + "+(the" + S + "+)?$", Options);
    private static readonly Regex TrailingThe = new(B + "the$", Options);
    private static readonly Regex Possessive = new(@"^['’]s" + E, RegexOptions.CultureInvariant);

    internal static bool RoomWords(string text) => Room.IsMatch(text);

    internal static bool IsOpener(string text) => Opener.IsMatch(text);

    internal static bool IsSimple(string text)
    {
        if (Hostile.IsMatch(text)) return false;
        var shortQuestion = PythonText.RightStrip(text).EndsWith('?') && Words(text).Count <= 8;
        return Simple.IsMatch(text) || shortQuestion;
    }

    internal static List<string> Words(string text) => Words(text, unicode: false);

    private static List<string> Words(string text, bool unicode)
    {
        var words = new List<string>();
        foreach (Match match in (unicode ? UnicodeWordPattern : WordPattern).Matches(PythonText.Lower(text)))
        {
            var word = match.Value.Trim('\'');
            if (word.Length > 0) words.Add(word);
        }
        return words;
    }

    private static HashSet<string> Content(string text) => [.. Words(text).Where(word => !Stop.Contains(word) && word.Length > 1)];

    private static bool MatchesWord(string a, string b)
    {
        if (a == b) return true;
        var (shortWord, longWord) = b.Length < a.Length ? (b, a) : (a, b);
        return shortWord.Length >= 4 && longWord.StartsWith(shortWord, StringComparison.Ordinal);
    }

    private static List<string> NameParts(string name, bool unicode)
    {
        var parts = Words(name, unicode);
        if (parts.Count > 1 && parts[0] == "the") parts.RemoveAt(0);
        return parts;
    }

    // Names repeat (the same few people in every request), so their patterns are kept; the bound only stops growth.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> NamePatterns = new(StringComparer.Ordinal);

    private static Regex NamePattern(List<string> parts)
    {
        var key = string.Join('\n', parts);
        if (NamePatterns.TryGetValue(key, out var pattern)) return pattern;
        if (NamePatterns.Count >= 1_024) NamePatterns.Clear();
        return NamePatterns.GetOrAdd(key, _ => new(B + string.Join(PythonText.NotWord + "+", parts.Select(Regex.Escape)) + E, Options));
    }

    private static bool NameHit(string name, List<string> lineWords)
    {
        var parts = NameParts(name, unicode: false);
        var n = parts.Count;
        if (n == 0) return false;
        for (var i = 0; i + n <= lineWords.Count; i++)
            if (lineWords.Skip(i).Take(n).SequenceEqual(parts)) return true;
        return false;
    }

    /// <summary>
    /// How the line uses a name (the reference's <c>name_use</c>, guide 0.3): <see cref="Call"/> when it calls that person
    /// (at the start, after a greeting or "hey", or set off by commas, or at the end after a comma), <see cref="Mention"/>
    /// when it only talks about them ("tell Wren", "talking to the mechanic", "Wren's horse"), null when the name is
    /// absent. <paramref name="unicodeName"/> reads the name's words with every script's letters instead of only a-z and
    /// 0-9, which the reference does; the line is read the same either way.
    /// </summary>
    internal static string? NameUse(string name, string text, bool unicodeName = false)
    {
        var parts = NameParts(name, unicodeName);
        if (parts.Count == 0) return null;
        string? use = null;
        foreach (Match match in NamePattern(parts).Matches(text))
        {
            var before = text[..match.Index];
            var after = text[(match.Index + match.Length)..];
            var b = PythonText.RightStrip(before);
            if (TrailingThe.IsMatch(b)) b = PythonText.RightStrip(TrailingThe.Replace(b, "", 1));
            // Only the words since the last comma or full stop count as a lead-in.
            var clause = b[(b.LastIndexOfAny([',', '.', '!', '?', ';', ':']) + 1)..];
            var lead = Words(clause, unicodeName).All(Lead.Contains);
            var opens = b.Length == 0 || ",!.?:;".Contains(b[^1]) || lead;
            var stripped = PythonText.LeftStrip(after);
            var closes = PythonText.Strip(after).Length == 0 || ",!.?:;".Contains(stripped[0]);
            if (Neighbour.IsMatch(before)) use ??= Mention;
            else if (Possessive.IsMatch(after)) use ??= Mention;
            else if (opens && (closes || lead || b.Length == 0)) return Call;
            else use = Mention;
        }
        return use;
    }

    private static bool NeighbourOf(AudienceCard card, AudienceRequest request)
    {
        var withs = card.Features.Where(feature => PythonText.Lower(feature.Key) == "with" && feature.Visible)
            .Select(feature => feature.Value).ToList();
        if (withs.Count == 0) return false;
        foreach (var other in request.Present)
        {
            if (other.Id == card.Id) continue;
            if (!withs.Any(with => other.Names.Any(name => NameHit(name, Words(with))))) continue;
            foreach (var name in other.Names)
            {
                var parts = NameParts(name, unicode: false);
                if (parts.Count == 0) continue;
                var match = NamePattern(parts).Match(request.Text);
                if (match.Success && Neighbour.IsMatch(request.Text[..match.Index])) return true;
            }
        }
        return false;
    }

    private sealed record Evidence(IReadOnlyCollection<string> Words, bool WordsSet = false, bool WordsGroup = false,
        bool Benign = false, bool WordsRoom = false);

    private static Evidence WordsEvidence(AudienceRequest request)
    {
        var text = request.Text;
        var line = Words(text);
        var benign = IsSimple(text);
        var named = request.Present.Where(card => card.Names.Any(name => NameUse(name, text) == Call)).Select(card => card.Id).ToList();
        if (named.Count > 0) return new(named, WordsSet: named.Count > 1, Benign: benign);
        var neighbours = request.Present.Where(card => NeighbourOf(card, request)).Select(card => card.Id).ToList();
        if (neighbours.Count == 1) return new(neighbours, Benign: benign);
        if (Pair.IsMatch(text))
            return request.Present.Count == 2
                ? new([.. request.Ids], WordsSet: true, Benign: benign)
                : new([], WordsGroup: true, Benign: benign);
        // Rule 2 before rule 2b: "Everyone, has anyone...?" is a group line.
        if (Group.IsMatch(text)) return new([], WordsGroup: true, Benign: benign);
        if (RoomWords(text)) return new([], WordsRoom: true, Benign: benign);
        var scores = DescriptionScores(request, line);
        var top = scores.Max();
        if (top == 0) return new([], Benign: benign);
        return new([.. request.Present.Where((_, index) => scores[index] == top).Select(card => card.Id)], Benign: benign);
    }

    private static int[] DescriptionScores(AudienceRequest request, List<string> line)
    {
        var lineContent = line.Where(word => !Stop.Contains(word)).ToHashSet();
        return [.. request.Present.Select(card =>
        {
            var best = 0;
            foreach (var feature in card.Features)
                if (feature.Visible)
                    best = Math.Max(best, Content(feature.Value).Count(word => lineContent.Any(lineWord => MatchesWord(word, lineWord))));
            return best;
        })];
    }

    private sealed record Label(IReadOnlyList<string> Addressed, bool Vague = false, bool Group = false);

    // The reference's history_signals: (asker, partner) from the last history line; facts are never given.
    private static (string? Asker, string? Partner) HistorySignals(AudienceRequest request)
    {
        string? asker = null, partner = null;
        if (request.History.Count > 0)
        {
            var last = request.History[^1];
            if (last.Speaker != AudienceRequest.Player
                && ((last.To.Count == 1 && last.To[0] == AudienceRequest.Player) || (last.To.Count == 0 && request.Present.Count == 1)))
            {
                partner = last.Speaker;
                if (EndsWithQuestion(last.Text)) asker = last.Speaker;
            }
            else if (last.Speaker == AudienceRequest.Player && last.To.Count == 1)
                partner = last.To[0];
        }
        var ids = request.Ids.ToHashSet();
        return (asker is not null && ids.Contains(asker) ? asker : null, partner is not null && ids.Contains(partner) ? partner : null);
    }

    // text.rstrip().rstrip('"\'').endswith("?")
    private static bool EndsWithQuestion(string text) => PythonText.RightStrip(text).TrimEnd('"', '\'').EndsWith('?');

    /// <summary>Who the speaker was answering: the one who last said something to them or to the room, if present.</summary>
    internal static string? Answered(AudienceRequest request)
    {
        for (var index = request.History.Count - 1; index >= 0; index--)
        {
            var line = request.History[index];
            if (line.Speaker != AudienceRequest.Player && (line.To.Contains(AudienceRequest.Player) || line.To.Count == 0))
                return request.Ids.Contains(line.Speaker) ? line.Speaker : null;
        }
        return null;
    }

    private static List<string> Ordered(AudienceRequest request, IEnumerable<string?> ids)
    {
        var set = ids.OfType<string>().ToHashSet();
        return [.. request.Ids.Where(set.Contains)];
    }

    private static Label Agree(AudienceRequest request, IEnumerable<string?> signals, IReadOnlyList<string> fallback)
    {
        var pointed = Ordered(request, signals);
        if (pointed.Count == 1) return new(pointed);
        if (pointed.Count >= 2) return new(pointed, Vague: true);
        return fallback.Count >= 2 ? new(fallback, Vague: true) : new(fallback);
    }

    // The reference's resolve, with every spatial signal unknown and the player speaking.
    private static Label Resolve(AudienceRequest request, Evidence evidence)
    {
        var ids = request.Ids.ToList();
        if (ids.Count == 1) return new(ids, Group: evidence.WordsGroup || evidence.WordsRoom);  // rule 1
        if (evidence.WordsGroup || evidence.WordsRoom) return new(ids, Group: true);           // rules 2 and 2b (nobody is known in a group)
        var words = Ordered(request, evidence.Words);
        if (words.Count == 1 || (words.Count > 0 && evidence.WordsSet)) return new(words);    // rule 3, clear
        var (asker, partner) = HistorySignals(request);
        if (words.Count > 0)                                                                  // rule 3, a description that fits several
            return Agree(request, [words.Contains(asker!) ? asker : null, words.Contains(partner!) ? partner : null], words);
        if (asker is not null) return new([asker]);                                           // rule 4, a bare answer
        // Rule 5, a simple harmless line: a follow-up goes to the partner, and so does an opener, since nobody is known
        // to be looked at, grouped or near; else the whole group.
        if (evidence.Benign) return partner is not null ? new([partner]) : new(ids, Group: true);
        return Agree(request, [partner], ids);                                                // rule 4: nobody is known far away
    }

    /// <summary>The rules' answer: certainty for a clear line, an even split among the candidates for a vague one.</summary>
    internal static AudienceAnswer Answer(AudienceRequest request)
    {
        var label = Resolve(request, WordsEvidence(request));
        var share = label.Vague ? 1.0 / label.Addressed.Count : 1.0;
        return new([.. request.Ids.Select(id => label.Addressed.Contains(id) ? share : 0.0)], label.Vague ? 1.0 : 0.0, label.Group ? 1.0 : 0.0);
    }

    /// <summary>The word matcher's raw signals, per person and for the line (the reference's <c>match_signals</c>).</summary>
    internal static (IReadOnlyList<double[]> Person, double[] Line) MatchSignals(AudienceRequest request)
    {
        var text = request.Text;
        var desc = DescriptionScores(request, Words(text));
        var top = desc.Length > 0 ? desc.Max() : 0;
        var person = new List<double[]>(request.Present.Count);
        for (var index = 0; index < request.Present.Count; index++)
        {
            var card = request.Present[index];
            var uses = card.Names.Select(name => NameUse(name, text)).ToHashSet();
            var called = uses.Contains(Call);
            person.Add([called ? 1 : 0, uses.Contains(Mention) && !called ? 1 : 0, Math.Min(desc[index], 3) / 3.0,
                desc[index] == top && desc[index] > 0 ? 1 : 0, NeighbourOf(card, request) ? 1 : 0]);
        }
        return (person, [Group.IsMatch(text) ? 1 : 0, Pair.IsMatch(text) ? 1 : 0, IsSimple(text) ? 1 : 0, IsOpener(text) ? 1 : 0]);
    }
}
