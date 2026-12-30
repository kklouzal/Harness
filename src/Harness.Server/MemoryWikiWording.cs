using System.Text.RegularExpressions;

// Page text states knowledge, never how Harness came by it (docs/memory.md "Page wording"). Core records who established a
// block, with which authority and when, beside the text (MemoryWikiProvenance), but the curator copied those request fields
// into the prose: "According to a direct dream nomination (2026-12-12; evidence: user; unverified report), the user is …",
// "## Observed limits (Dream nomination, observed authority, effective …; toolsSucceeded=true; not independently verified)".
//
// Clean rewrites exactly those forms and nothing else: in new text before it is validated and reviewed, and once in the
// stored pages (CleanStoredPagesAsync, schema 65). It keeps what the reader needs: whose claim it is, "Observed" or
// "Reported" with the day, the day a statement such as "next week" reads from, "not independently verified" and every part
// of a bracket that is no request field. Code and HTML are left as written. The rules need Harness's own field names, so a
// page about nominations, evidence or dreams of another kind is unchanged, and one about Harness's own memory (About) loses
// only brackets and openers made of request fields. Every pattern is linear on a whole page, or runs on one bounded unit.
internal static partial class MemoryWikiWording
{
    // The rewritten page and, for each of its units, the index of the unit it was.
    internal sealed record Page(string Markdown, IReadOnlyList<int> Kept);

    // Longer units are left as written: no statement with request fields comes near it, and it bounds the matching.
    internal const int MaxUnitLength = 8_000;

    internal static string Clean(string markdown) => Rewrite(markdown)?.Markdown ?? markdown;

    // Null when nothing changes, also when the units of the result would not be the kept units one for one.
    internal static Page? Rewrite(string markdown)
    {
        var named = FieldNames().IsMatch(markdown);
        if (!named && !FieldForms().IsMatch(markdown)) return null;
        var about = About(markdown);
        named &= !about && !OtherNomination().IsMatch(markdown);
        var units = MemoryWikiBlocks.Parse(markdown);
        var changes = new Dictionary<int, string>();
        for (var index = 0; index < units.Count; index++)
        {
            var unit = units[index];
            if (unit.Key.StartsWith('\0') || unit.Text.Length > MaxUnitLength) continue;
            var text = unit.Heading ? Heading(unit.Text, named, about) : Body(unit.Text, named, about);
            if (text == unit.Text) continue;
            if (text.Length > 0 && (MemoryWikiBlocks.Parse(text) is not [var only] || only.Heading != unit.Heading)) continue;
            changes[index] = text;
        }
        var kept = Enumerable.Range(0, units.Count).Where(index => !changes.TryGetValue(index, out var text) || text.Length > 0).ToArray();
        if (changes.Count == 0 || kept.Length == 0) return null;
        var rewritten = MemoryCuratorChangeReview.Apply(markdown, units, changes, new Dictionary<int, List<string>>());
        var result = MemoryWikiBlocks.Parse(rewritten);
        return result.Count == kept.Length && result.Zip(kept).All(pair => pair.First.Heading == units[pair.Second].Heading)
            ? new(rewritten, kept) : null;
    }

    // A text about Harness's own memory: there "a Dream nomination" is the subject, not the request behind a statement.
    private static bool About(string markdown) => Subject().IsMatch(markdown)
        || markdown.Split('\n').Any(line => Curation().IsMatch(line) && Nominations().IsMatch(line));

    private static string Heading(string text, bool named, bool about)
    {
        var direct = false;
        var cleaned = Parenthesis().Replace(text, match =>
        {
            if (Source.Read(match.Groups["in"].Value, named) is not { } source) return match.Value;
            direct |= source.Class == "direct";
            return Bracketed(match.Groups["space"].Value, source.Label(Led(text[..match.Index]), text[..match.Index], heading: true));
        });
        var fields = cleaned != text;
        if (!about)
        {
            cleaned = DirectNominationHeading().Replace(cleaned, "$1From the user");
            if (direct) cleaned = DirectHeading().Replace(cleaned, "$1User ");
            // "Dream nomination rules" is a subject; "Observed Dream nomination limits" is not.
            var plain = NominationAdjective().Replace(cleaned, match => fields || Led(cleaned[..match.Index]) ? "" : match.Value);
            if (named && Led(plain)) plain = NominationNoun().Replace(plain, "");
            if (plain != cleaned) cleaned = RepeatedClass().Replace(plain, match => Led(plain[..match.Index]) ? $"({match.Groups[1].Value})" : match.Value);
            cleaned = HeadingStart().Replace(cleaned, match => char.IsUpper(HeadingStart().Match(text).Value.LastOrDefault())
                ? match.Value[..^1] + char.ToUpperInvariant(match.Value[^1]) : match.Value);
        }
        return cleaned == text || !cleaned.Any(char.IsLetterOrDigit) ? text : cleaned.TrimEnd();
    }

    private static string Body(string text, bool named, bool about)
    {
        // The first line of a list item carries what is nested in it.
        bool Removable(Match match) => match.Index > 0 || match.Length >= text.Length || !MemoryWikiBlocks.StartsListItem(text);
        var cleaned = EvidenceLine().Replace(text, match => Removable(match) && Source.Only(match.Groups["rest"].Value) ? "" : match.Value);
        cleaned = EvidenceSentence().Replace(cleaned, match => Source.Only(match.Groups["rest"].Value.TrimEnd(' ', '\t', '\r', '.')) ? "" : match.Value);
        if (string.IsNullOrWhiteSpace(cleaned)) return "";
        cleaned = AccordingTo().Replace(cleaned, match =>
        {
            var source = Source.Read(match.Groups["in"].Value, named, always: true)!;
            var lead = match.Groups["lead"].Value;
            var kind = match.Groups["class"].Value.ToLowerInvariant();
            var request = match.Groups["note"].Success ? named && kind.Length > 0 || Source.Marked(match.Groups["in"].Value, named: false)
                : named || kind.Length > 0 || !match.Groups["bare"].Success;
            if (!request || source.Other.Length > 0) return match.Value;
            if (match.Groups["end"].Value.Contains('*'))
            {
                if (!lead.EndsWith("**", StringComparison.Ordinal)) return match.Value;
                lead = lead[..^2];
            }
            return lead + Statement(kind.Length == 0 ? source.Class : kind, source, match.Groups["next"].Value, Rest(cleaned, match),
                char.IsUpper(match.Groups["how"].Value[0]));
        });
        cleaned = ClassOpener().Replace(cleaned, match => Source.Marked(match.Groups["rest"].Value, named)
                && Source.Flat(match.Groups["rest"].Value) is { } source
                // "Reported by user (…): " keeps whose it is.
                && Source.Flat(match.Groups["rest"].Value.Split('(')[0]) is not { Class: "direct" }
            ? match.Groups["lead"].Value + Prefix(match.Groups["class"].Value, source).TrimEnd()
                + (match.Groups["lead"].Value.EndsWith("**", StringComparison.Ordinal) ? "**" : "")
            : match.Value);
        cleaned = ReportSays().Replace(cleaned, match =>
        {
            var source = Source.Read(match.Groups["in"].Value, named, always: true)!;
            var kind = match.Groups["class"].Value;
            return source.Other.Length > 0 ? match.Value
                : match.Groups["lead"].Value + Prefix(kind.Length == 0 ? "reported" : kind, source) + match.Groups["next"].Value;
        });
        if (!about)
        {
            var says = false;
            cleaned = NominationSays().Replace(cleaned, match =>
            {
                var source = Source.Read(match.Groups["in"].Value, named, always: true)!;
                if (source.Other.Length > 0 || match.Groups["bare"].Success && !named) return match.Value;
                says = true;
                var rest = Rest(cleaned, match);
                var kind = match.Groups["class"].Value.ToLowerInvariant();
                if (kind.Length == 0) kind = source.Class ?? (Qualified().IsMatch(rest) ? "" : "reported");
                return match.Groups["lead"].Value + Statement(kind, source, match.Groups["next"].Value, rest, upper: true);
            });
            if (named) cleaned = NominationLabel().Replace(cleaned, "$1$2");
            if (says) cleaned = AlsoReports().Replace(cleaned, "; ");
        }
        cleaned = Parenthesis().Replace(cleaned, match =>
        {
            if (Source.Read(match.Groups["in"].Value, named) is not { } source) return match.Value;
            var line = cleaned[Math.Min(match.Index, cleaned.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1)..match.Index];
            // Its own sentence says so, or the statement opens with it; an earlier sentence can be about another claim.
            var led = ClassLead().IsMatch(line) || Led(line[(SentenceEnd().Matches(line).LastOrDefault() is { } end ? end.Index : 0)..]);
            return Bracketed(match.Groups["space"].Value, source.Label(led, line, heading: false));
        });
        // A bold line is the label of what follows it, or is nested in it.
        static bool Bold(Match match) => match.Groups["lead"].Value.EndsWith("**", StringComparison.Ordinal);
        cleaned = ProvenanceLine().Replace(cleaned, match => (Bold(match) || Removable(match)) && Source.Marked(match.Groups["rest"].Value, named)
                && Source.Flat(match.Groups["rest"].Value) is { } source
            ? Bold(match)
                ? match.Groups["lead"].Value + Prefix(match.Groups["class"].Value, source)[..^2] + "**" + match.Groups["end"].Value
                : source.Qualifier is null ? "" : match.Groups["lead"].Value + Upper(source.Qualifier) + "." + match.Groups["end"].Value
            : match.Value);
        cleaned = ClaimsFrom().Replace(cleaned, match => Source.Flat("effective " + match.Groups["rest"].Value) is { Day: { } day }
            ? $"{match.Groups["class"].Value} claims from {day}, not independently verified" : match.Value);
        cleaned = VerifiedBeyond().Replace(cleaned, "$1");
        if (!about)
        {
            cleaned = ClaimAdjective().Replace(cleaned, "$1 ");
            cleaned = ClaimNoun().Replace(cleaned, match => match.Groups["bare"].Success && !named ? match.Value
                : match.Groups[1].Value + (match.Groups["many"].Length > 0 ? " claims" : " claim"));
            cleaned = ToolsClause().Replace(cleaned, "");
            cleaned = ToolsFailed().Replace(cleaned, "no successful tool call");
            cleaned = DelegatedReport().Replace(cleaned, match => match.Groups["article"].Success ? match.Groups["article"].Value + "n " + match.Groups["noun"].Value
                : Cased(match.Groups["noun"].Value, char.IsUpper(match.Groups["word"].Value[0])));
            if (named)
                cleaned = Delegated().Replace(cleaned, match => match.Groups[1].Value + (match.Groups[1].Length == 1 && match.Groups[2].Value[0] is 'i' or 'I' ? "n " : " "));
            cleaned = NominationReport().Replace(cleaned, match =>
            {
                var order = match.Groups["order"].Value;
                var article = match.Groups["article"].Value;
                // "a nomination" is nothing a request was named by; "the nomination" is.
                if (match.Groups["bare"].Success && (!named || article is "A" or "An" or "a" or "an" && order.Length == 0 && !match.Groups["class"].Success)) return match.Value;
                var noun = match.Groups["class"].Value.ToLowerInvariant() switch { "direct" => "user statement", "" or "observed" or "reported" => "report", _ => "participant statement" };
                if (match.Groups["many"].Length > 0) return $"{article} {order}{noun}s";
                if (article is "A" or "An" or "a" or "an") article = article[..1] + (order.StartsWith("e", StringComparison.OrdinalIgnoreCase) ? "n" : "");
                return $"{article} {order}{noun}" + (match.Groups["day"].Success ? " from " + match.Groups["day"].Value : "")
                    + (match.Groups["reports"].Success ? " notes" : "");
            });
        }
        cleaned = AuthorityClause().Replace(cleaned, "$1");
        if (string.IsNullOrWhiteSpace(cleaned) || !cleaned.Any(char.IsLetterOrDigit)) return "";
        return cleaned == text ? text : (char.IsWhiteSpace(text[0]) ? cleaned : cleaned.TrimStart()).TrimEnd();
    }

    private static string Rest(string text, Match match)
    {
        var end = text.IndexOf('\n', match.Index + match.Length);
        return text[(match.Index + match.Length)..(end < 0 ? text.Length : end)];
    }

    // The statement of an opener, without the opener: an observation or report says so, another person's names them, and
    // what the user said is the plain statement. A statement read from its day ("next week") keeps the day.
    private static string Statement(string? kind, Source source, string next, string rest, bool upper)
    {
        if (kind is not null && (kind.StartsWith("observed", StringComparison.Ordinal) || kind.StartsWith("reported", StringComparison.Ordinal)))
            return Cased(Prefix(kind, source), upper) + next;
        var limits = Limits(kind, source.Qualifier);
        var day = ReadFromItsDay(next + rest) ? source.Day : null;
        if ((kind is "speaker" or "speaker-attributed" || source.Names is not null) && !source.OwnStatement(next + rest))
            return Cased($"according to {source.Names ?? "a group participant"}{Notes(day, limits)}, ", upper) + next;
        if (day is not null) return Cased($"as of {day}{Notes(limits)}, ", upper) + next;
        if (limits is not null) return Cased(limits, upper) + ": " + next;
        return upper && Opening().IsMatch(next + rest) ? Upper(next) : next;
    }

    // A named person's own statement is no unverified report; that it was not verified stays.
    private static string? Limits(string? kind, string? qualifier) =>
        kind is "direct" or "speaker" or "speaker-attributed" && qualifier != "not independently verified" ? null : qualifier;

    // "Observed 2026-12-23 (not independently verified): "
    private static string Prefix(string kind, Source source) =>
        (kind.StartsWith("observed", StringComparison.OrdinalIgnoreCase) ? "Observed" : "Reported")
        + (source.Day is { } day ? " " + day : "") + Notes(source.Names is null ? null : "according to " + source.Names, source.Qualifier) + ": ";

    private static string Notes(params string?[] notes) =>
        notes.Any(note => note is not null) ? $" ({string.Join(", ", notes.Where(note => note is not null))})" : "";

    private static string Bracketed(string space, string label) => label.Length == 0 ? "" : $"{(space.Length == 0 ? "" : " ")}({label})";

    private static string Upper(string text) => char.ToUpperInvariant(text[0]) + text[1..];
    private static string Cased(string text, bool upper) => upper ? Upper(text) : char.ToLowerInvariant(text[0]) + text[1..];

    private static bool ReadFromItsDay(string statement) => RelativeTime().IsMatch(statement) && !statement.Contains("as of", StringComparison.OrdinalIgnoreCase);

    // Whether the text before a bracket already says it is an observation or a report.
    private static bool Led(string text) => ClassWord().IsMatch(text);

    // What a bracket or opener of request fields says: the authority class, the day, the qualifier, the participants named and
    // the parts that are no request field, with their separators.
    private sealed record Source(string? Class, string? Day, string? Qualifier, string? Names, string Other, bool Effective)
    {
        // Null when the text names no request field (unless always).
        internal static Source? Read(string text, bool named, bool always = false)
        {
            var kinds = new List<string>();
            var other = new List<(string Separator, string Text)>();
            var names = new List<string>();
            string? day = null, effective = null, qualifier = null, from = null;
            var fields = 0;
            var parts = Separator().Split(text);
            // The parts just before "Robin and Sam as group participants" are names too: "evidence: Ann, Robin and Sam as …".
            var list = 0;
            for (var index = 0; index < parts.Length; index += 2)
            {
                var separator = index == 0 ? "" : parts[index - 1] + " ";
                var part = parts[index].Trim();
                if (!part.Any(char.IsLetterOrDigit)) continue;
                var item = part.Replace("\x60", "", StringComparison.Ordinal);
                if (separator == "; " || item.StartsWith("evidence", StringComparison.OrdinalIgnoreCase)) list = other.Count;
                if (QualifierItem().Match(item) is { Success: true } qualified)
                {
                    qualifier ??= qualified.Groups[1].Value.ToLowerInvariant();
                    list = other.Count;
                    continue;
                }
                if (OwnerInGroup().Match(item) is { Success: true } owner && (owner.Groups["more"].Length == 0 || IsField(owner.Groups["more"].Value)))
                {
                    fields++;
                    if (from != "speaker") from = "direct";
                    list = other.Count;
                    continue;
                }
                if (Participants().Match(item) is { Success: true } people && (people.Groups["more"].Length == 0 || IsField(people.Groups["more"].Value)))
                {
                    fields++;
                    from = "speaker";
                    names.Add(People(string.Join(", ", other.Skip(list).Select(entry => entry.Text).Append(people.Groups["names"].Value))));
                    other.RemoveRange(list, other.Count - list);
                    continue;
                }
                if (!IsField(item))
                {
                    other.Add((separator, DecisionTime().Replace(part, "$1$2 $3")));
                    continue;
                }
                list = other.Count;
                // A day alone is no request field: many brackets have one.
                if (!DayItem().IsMatch(item)) fields++;
                foreach (Match kind in KindWord().Matches(item)) if (!kinds.Contains(kind.Value.ToLowerInvariant())) kinds.Add(kind.Value.ToLowerInvariant());
                if (from != "speaker" && SourceWord().Match(item) is { Success: true } sender) from = sender.Groups["user"].Success ? "direct" : from ?? "reported";
                foreach (Match time in DayTime().Matches(item))
                {
                    day = time.Groups[1].Value;
                    if (item.Contains("effective", StringComparison.OrdinalIgnoreCase)) effective ??= day;
                }
            }
            if (!always && (fields == 0 || !Marked(text, named) && !(other.Count == 0 && ClassEffective().IsMatch(text)))) return null;
            // The authority the text names, else whose messages it names.
            var claimed = kinds.Where(kind => kind is "observed" or "reported").ToArray();
            var type = claimed.Length > 0 ? string.Join('/', claimed) : kinds.Contains("speaker") ? "speaker" : kinds.Contains("direct") ? "direct" : from;
            return new(type, effective ?? day, Limits(type == "speaker" && names.Count == 0 ? null : type, qualifier), names.Count == 0 ? null : string.Join(", ", names.Distinct()),
                string.Concat(other.Select((entry, index) => index == 0 ? entry.Text : entry.Separator + entry.Text)), effective is not null);
        }

        // The same for text whose brackets are part of it; null when it names a person or anything that is no request field or qualifier.
        internal static Source? Flat(string text) =>
            Read(text.Replace("**", "", StringComparison.Ordinal).Replace("(", "; ", StringComparison.Ordinal).Replace(")", "; ", StringComparison.Ordinal),
                named: false, always: true) is { Other.Length: 0, Names: null } source ? source : null;

        internal static bool Only(string text) => Marked("evidence: " + text, named: false) && Flat(text) is not null;

        internal static bool Marked(string text, bool named) => Mark().IsMatch(text) || named && LooseMark().IsMatch(text);

        // Words such as "same" or "internal" are a field only beside one.
        private static bool IsField(string text) => FieldItem().IsMatch(text) && FieldWord().IsMatch(text);

        private static string People(string names)
        {
            names = names.StartsWith("evidence: ", StringComparison.OrdinalIgnoreCase) ? names[10..] : names;
            var and = names.IndexOf(" and ", StringComparison.Ordinal);
            return and < 0 || !IsField(names[..and]) ? names
                : (SourceWord().Match(names[..and]).Groups["user"].Success ? "the user and " : "") + names[(and + 5)..];
        }

        // A statement that opens with the name of the one who made it needs no "According to".
        internal bool OwnStatement(string statement)
        {
            var text = statement[LeadMarker().Match(statement).Length..].TrimStart('*');
            return Names is not null && text.StartsWith(Names, StringComparison.OrdinalIgnoreCase)
                && (text.Length == Names.Length || !char.IsLetterOrDigit(text[Names.Length]));
        }

        // The bracket without the request fields, beside the statement (or heading) it belongs to.
        internal string Label(bool led, string statement, bool heading)
        {
            var claimed = Class is not (null or "direct" or "speaker");
            var parts = new List<string?>();
            if (claimed) parts.Add(led ? Day : Class + (Day is null ? "" : " " + Day));
            var attributed = Attributed().IsMatch(statement);
            if (Names is null ? Class == "speaker" && !attributed
                : !OwnStatement(statement) && !(attributed && statement.Contains(Names, StringComparison.OrdinalIgnoreCase)))
                parts.Add("according to " + (Names ?? "a group participant"));
            if (Class == "speaker") parts.Add(heading || ReadFromItsDay(statement) ? Day : null);
            else if (Class == "direct" && (heading || !DirectLead().IsMatch(statement))) parts.Add(Day is not null && ReadFromItsDay(statement) ? "as of " + Day : null);
            else if (!claimed) parts.Add(Day is not null && Class is null && Effective ? "as of " + Day : Day);
            if (Other.Length > 0) parts.Add(Other);
            // A heading that says "observed" or "reported" needs no second qualifier; a statement keeps its own.
            if (!(heading && (claimed || led))) parts.Add(Qualifier);
            return string.Join(", ", parts.Where(part => !string.IsNullOrEmpty(part)));
        }
    }

    private const string Day = @"[0-9]{4}-[0-9]{2}-[0-9]{2}";
    // The words for a request that also name other things: a bare "nomination", and a dream note, which people keep of their own
    // dreams. They count only in a text that holds Harness's field names, and a dream note only with its class ("a reported dream note").
    private const string Bare = @"(?<bare>nomination|(?<=(?:direct|observed|reported|speaker|attributed) )dream[- ]note)";
    private const string Marker = @"(?:(?:[-*+]|[0-9]{1,9}[.)])[ \t]+)?";
    private const string LeadText = @"^(?<lead>[ \t]*" + Marker + @"(?:\*\*)?)";
    private const string ClassEffectiveText = @"\b(?:observed|reported|direct|report)\b.*\beffective " + Day;
    // What follows a noun, not what one more noun starts with.
    private const string NoNoun = @"(?!(?:was|were|is|are|has|had|have|does|did|do|and|or|but|that|of|on|in|to|at|by|from|with|for|which|also|not|says?|said|states?|stated|reports?|reported|notes?|claims (?!(?:are|were|about|of|on|in|and|or|from|have)\b)\w+)\b)";
    // The same after a hyphened name, which is no noun itself: "delegated-report state claims extend …".
    private const string NoVerb = @"(?!(?:was|were|is|are|has|had|have|does|did|do|and|or|but|that|of|on|in|to|at|by|from|with|for|which|also|not|says?|said|stated|reported)\b)";
    private const RegexOptions Lines = RegexOptions.Multiline | RegexOptions.CultureInvariant;
    private const RegexOptions AnyCase = Lines | RegexOptions.IgnoreCase;

    // Names only Harness's requests have.
    [GeneratedRegex(@"dream[- ]nominations?\b|\b(?:observed|reported|direct|speaker) authority\b|\bauthority:? (?:observed|reported|direct|speaker)\b|\b(?:observed|reported|direct|speaker-attributed)(?: user)? nominations?\b|tools? ?succeeded|\bdelegated[- ]assistant[- ]report", AnyCase)]
    private static partial Regex FieldNames();

    // Forms that request fields take without such a name. A text with neither is not looked at further.
    [GeneratedRegex(@"\beffective " + Day + @"|\(source: dream\b|\bevidence(?:\*\*)?:|\bdelegated[- ](?:instruction|report)|\bsame authority\b|\b(?:observed|reported) assistant[- ]report\b", AnyCase)]
    private static partial Regex FieldForms();

    // A nomination of another kind: there a bare "the nomination" is not a request.
    [GeneratedRegex(@"\bnominat(?:e[ds]?|ing|ors?)\b|\bnominees?\b|\b(?:awards?|prizes?|elections?)\b|\bnominations? (?:(?:for|of|as) (?![0-9])|letters?\b|periods?\b|committees?\b)|\b(?:gets?|got|wins?|won|receives?|received|earns?|earned|secured) (?:\w+ )?nominations?\b", AnyCase)]
    private static partial Regex OtherNomination();

    [GeneratedRegex(@"\b(?:memory|Wiki) curator\b|\b(?:[Ee]ach|[Ee]very|[Aa]ny|[Aa]ll|[Aa]) (?:(?:direct|observed|reported|speaker) )?(?:[Dd]ream )?nominations? (?:is|are|may|must|can|cannot|carry|carries|holds?|needs?|has|have)\b|\b[Dd]ream nominations (?:are|may|must|can|cannot|carry|hold|need|have|never)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Subject();

    [GeneratedRegex(@"\b(?:Dreaming|curator|curated)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Curation();

    [GeneratedRegex(@"\bnominations?\b", RegexOptions.CultureInvariant)]
    private static partial Regex Nominations();

    // Field names that make a bracket Harness's: other brackets stay.
    [GeneratedRegex(@"\bdream[- ]nominations?\b|\bsource: dream\b(?![- ]note)|\b(?:observed|reported|direct|speaker) authority\b|\bauthority:? (?:observed|reported|direct|speaker)\b|\bsame authority\b|\bdirect (?:user )?nominations?\b|tools? ?succeeded|\bdelegated[- ](?:assistant|instruction|report)|\b(?:observed|reported) assistant[- ]report\b|\beffective " + Day + @"T|\bas (?:a )?group participants?\b|\bevidence: (?:the |an? )?(?:user(?! reports?\b)|owner in group|assistant|direct|delegated|dream nomination|scheduled|internal continuation)\b", AnyCase)]
    private static partial Regex Mark();

    // The same, where the text is known to hold request fields.
    [GeneratedRegex(@"\bdream\b(?![- ]note)|\b(?:same|supplied|later|earlier|observed|reported) nominations?\b|\bsame (?:observed|reported)\b|\bevidence\b|" + ClassEffectiveText, AnyCase | RegexOptions.Singleline)]
    private static partial Regex LooseMark();

    [GeneratedRegex(ClassEffectiveText, AnyCase | RegexOptions.Singleline)]
    private static partial Regex ClassEffective();

    [GeneratedRegex(@"(?<space>(?<![ \t])[ \t]*)(?<!\])\((?<in>[^()\n]*(?:\([^()\n]*\)[^()\n]*)*)\)", Lines)]
    private static partial Regex Parenthesis();

    // The end of a part of a bracket; a semicolon or comma inside a link or word is none.
    [GeneratedRegex(@"([;,])(?=\s|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex Separator();

    // One part of a bracket made only of request field words, days and times. Atomic: a word has one reading, so no text is slow.
    [GeneratedRegex(@"\A(?>(?:same|later|earlier|one|two|both|and|or|an?|the|at|on|in|from|by|with|dream|nominations?|notes?|observed|reported|direct|speaker(?:-attributed)?|user|owner|group|participants?|assistant(?:-report)?|delegated(?:-report)?|reports?|instructions?|messages?|scheduled|requests?|spoken|evidence|authority|effective|dated|times?|timestamps?|tools?|succeeded|toolsSucceeded|true|false|null|success|internal|continuation|harness|events|appended|qualification|retained|source|where|that|" + Day + @"T?[0-9:.]*Z?|[0-9]{1,2}:[0-9]{2}(?::[0-9.]+)?Z?)(?!\w)|[\s/=–:.&-])+\z", AnyCase)]
    private static partial Regex FieldItem();

    // What such a part must hold to be a field: the other words can be a statement's own.
    [GeneratedRegex(@"\b(?:dream|nominations?|notes?|observed|reported|direct|speaker|user|owner|participants?|assistant|delegated|reports?|instructions?|messages?|scheduled|spoken|evidence|authority|effective|timestamps?|tools?|toolsSucceeded|succeeded|continuation|harness|same time|qualification retained)\b|" + Day + @"|\b[0-9]{1,2}:[0-9]{2}\b", AnyCase)]
    private static partial Regex FieldWord();

    [GeneratedRegex(@"\A(?:evidence:? )?(?<names>[^;:]*?[^;:\s]) as (?:a )?group participants?(?: and (?<more>.+))?\z", AnyCase)]
    private static partial Regex Participants();

    // Harness writes the user in a channel so; who else spoke there does not change that a statement with direct authority is theirs.
    [GeneratedRegex(@"\A(?:evidence:? )?(?:the )?owner in group [^;:]+?(?: and (?:a )?group participants? [^;:]+?| and (?<more>(?:an? )?(?:assistant|delegated|user)\b.*))?\z", AnyCase)]
    private static partial Regex OwnerInGroup();

    [GeneratedRegex(@"\A((?:not independently verified|unverified report|unverified))\b(?: (?:here|in this batch|beyond (?:the )?(?:reported |observed |dream )?(?:nominations?|(?:assistant )?reports?|tools?(?: success)?)))?\.?\z", AnyCase)]
    private static partial Regex QualifierItem();

    [GeneratedRegex(@"\b(?:observed|reported|direct|speaker)\b", AnyCase)]
    private static partial Regex KindWord();

    // Whose message an evidence part names. A message with Harness events appended is no person's alone.
    [GeneratedRegex(@"\A(?!.*\bevents\b).*?\b(?<user>user|owner)\b|\b(?:assistant|instructions?|reports?|scheduled|continuation|events)\b", AnyCase | RegexOptions.Singleline)]
    private static partial Regex SourceWord();

    // A word that opens a sentence; a name or an identifier (npm, eBay) keeps its spelling.
    [GeneratedRegex(@"\A(?:the|an?|this|that|these|those|it|its|they|their|he|she|his|her|we|our|you|your|there|all|any|each|every|no|some|both|when|if|while|after|before|since|until|as|at|by|for|from|in|on|to|with|without|use|do|never|always|only|not)(?=[\s,])", RegexOptions.CultureInvariant)]
    private static partial Regex Opening();

    // Words that say nothing without the day of the statement.
    [GeneratedRegex(@"\b(?:today|tonight|tomorrow|yesterday|now|currently|recently|lately|soon|upcoming|ago|(?:next|last|this|coming|past) (?:day|week|weekend|month|quarter|year|spring|summer|autumn|fall|winter|morning|evening|night|(?:mon|tues|wednes|thurs|fri|satur|sun)day))\b", AnyCase)]
    private static partial Regex RelativeTime();

    [GeneratedRegex(@"\b(?:according to|says?|said|claims?|claimed|reports?|reported)\b", AnyCase)]
    private static partial Regex Attributed();

    [GeneratedRegex(@"^\W*(?:later |earlier )?(?:observed|reported)\b", AnyCase)]
    private static partial Regex ClassLead();

    [GeneratedRegex(@"[.!?](?:\s|\z)", Lines)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^\W*direct\b", AnyCase)]
    private static partial Regex DirectLead();

    [GeneratedRegex(@"\A((?:later |earlier )?)direct (user decision) effective (" + Day + @")[T0-9:.]*Z?\z", AnyCase)]
    private static partial Regex DecisionTime();

    [GeneratedRegex("(" + Day + ")", Lines)]
    private static partial Regex DayTime();

    [GeneratedRegex(@"\A" + Day + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex DayItem();

    [GeneratedRegex(@"\b(?:observed|reported|reportedly)\b", AnyCase)]
    private static partial Regex ClassWord();

    [GeneratedRegex(@"\b(?:observed|reported|unverified|verified|attributed)\b", AnyCase)]
    private static partial Regex Qualified();

    [GeneratedRegex(@"\A#{1,6}[ \t]+[A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingStart();

    [GeneratedRegex(@"^(#{1,6}[ \t]+)direct user nominations?\b", AnyCase)]
    private static partial Regex DirectNominationHeading();

    [GeneratedRegex(@"^(#{1,6}[ \t]+)direct user (?=\S)", AnyCase)]
    private static partial Regex DirectHeading();

    [GeneratedRegex(@"\bdream[- ]nominations?[- ](?=\w)" + NoNoun + @"|(?<=\b(?:observed|reported) )dream-note (?=\w)", AnyCase)]
    private static partial Regex NominationAdjective();

    [GeneratedRegex(@"[ \t]+(?:dream[- ])?nominations?(?=[ \t]*(?:$|\())|(?<=\b(?:observed|reported) )(?:dream[- ])?nominations? and (?=\w)", AnyCase)]
    private static partial Regex NominationNoun();

    [GeneratedRegex(@"\((?:observed|reported), (" + Day + @")\)", AnyCase)]
    private static partial Regex RepeatedClass();

    [GeneratedRegex(@"^[ \t]*" + Marker + @"(?:\*\*)?evidence(?:\*\*)?:(?:\*\*)?[ \t]*(?<rest>[^\n]*)(?:\n|\z)", AnyCase)]
    private static partial Regex EvidenceLine();

    [GeneratedRegex(@"(?<=[.!?)])[ \t]+evidence: (?<rest>[^\n]*)$", AnyCase)]
    private static partial Regex EvidenceSentence();

    // At the start of a line or sentence, or after a label ("**Chess**: "). The bracket of a dream note must hold a request field.
    [GeneratedRegex(@"(?<lead>^[ \t]*(?:>[ \t]?)*" + Marker + @"(?:\[[ x]\][ \t]+)?(?:\*\*)?|(?<=[.!?:;—–]|:\*\*)[ \t]+(?:\*\*)?)(?<how>according to) an? (?:(?<class>direct|speaker-attributed|speaker|observed|reported) )?(?:dream[- ]nomination|(?<note>dream[- ]note)|(?<bare>nomination))(?: \((?<in>[^()\n]*)\)|(?=(?:\*\*)?[,:]))(?<end>\*\*[,:]?|[,:](?:\*\*)?)?(?: |[ \t]*\r?\n[ \t]*(?![-+*>#|0-9\x60]))(?<next>[^\s(])", AnyCase)]
    private static partial Regex AccordingTo();

    // "Observed/reported by delegated assistant report (tools succeeded) at …: ". The colon that ends it is outside its brackets.
    [GeneratedRegex(LeadText + @"(?<class>observed/reported|reported/observed|observed|reported)(?<rest>(?:[^:()\n]|\([^()\n]*\)|(?<=[0-9]):(?=[0-9])|(?<=evidence|authority):)*)(?<!evidence|authority):(?:\*\*)?(?=\s)", AnyCase)]
    private static partial Regex ClassOpener();

    [GeneratedRegex(LeadText + @"an? (?:(?<class>observed|reported) assistant[- ]report \((?<in>[^()\n]*(?:succeeded|delegated)[^()\n]*)\)|(?:(?<class>observed|reported) )?delegated assistant[- ]report(?: \((?<in>[^()\n]*)\))?) (?:states|says|reports)(?: that,?)? (?<next>\S)", AnyCase)]
    private static partial Regex ReportSays();

    // Only with "that": without it the verb can belong to the sentence ("reports the modules as completed").
    [GeneratedRegex(LeadText + @"(?:the|this|an?) (?:same |supplied )?(?:(?<class>observed|reported|direct) )?(?:dream[- ]nomination|" + Bare + @")(?: dated (?<in>" + Day + @")| \((?<in>[^()\n]*)\))? (?:reports|states|says|records|claims) that,? (?<next>\S)", AnyCase)]
    private static partial Regex NominationSays();

    [GeneratedRegex(@"^([ \t]*(?:[-*+][ \t]+)?\*\*)nomination \((" + Day + @")\)(?=:\*\*)", AnyCase)]
    private static partial Regex NominationLabel();

    [GeneratedRegex(@"; it also reports (?:that )?", AnyCase)]
    private static partial Regex AlsoReports();

    [GeneratedRegex(LeadText + @"(?<class>observed/reported|observed|reported)(?<rest>[^\n]*)(?<end>\n|\z)", AnyCase)]
    private static partial Regex ProvenanceLine();

    [GeneratedRegex(@"\A[ \t]*" + Marker, Lines)]
    private static partial Regex LeadMarker();

    [GeneratedRegex(@"\b(?<class>observed|reported) dream[- ]nominations effective (?<rest>" + Day + @"[^\n]*?)[;,] not independently verified", AnyCase)]
    private static partial Regex ClaimsFrom();

    [GeneratedRegex(@"\b(observed|reported) (?:(?:delegated[- ])?(?:assistant[- ])?report/)?(?:(?:dream-nomination|delegated-report|delegated assistant-report|assistant-report) (?=\w)" + NoVerb
        + @"|(?:dream nominations?|delegated (?:assistant )?report) (?=(?:claim|(?:fact|lesson|contrast|limitation|detail|finding|result)s?|claims(?=[ ]?(?:[.,;:()]|$|(?:are|were|about|of|on|in|and|or|from|have)\b)))\b))", AnyCase)]
    private static partial Regex ClaimAdjective();

    [GeneratedRegex(@"\b(observed|reported) (?:dream[- ]nomination|(?<bare>nomination))(?<many>s)?\b(?! (?:claims?|says?|states?|reports?|records?|notes?|describes?|shows?)\b)", AnyCase)]
    private static partial Regex ClaimNoun();

    [GeneratedRegex(@"\b(not independently verified) (?:in this batch|beyond the (?:reported tools?(?: success)?|nomination))\b", AnyCase)]
    private static partial Regex VerifiedBeyond();

    [GeneratedRegex(@"(?:[;,] (?:the report notes )?| with )\x60?toolsSucceeded ?[=:]? ?true\x60?(?=[.;,)]|$)", AnyCase)]
    private static partial Regex ToolsClause();

    [GeneratedRegex(@"(?<=[;,] (?:the report notes )?|\b(?:had|with) )\x60?toolsSucceeded ?[=:]? ?false\x60?(?=[.;,)]|$)", AnyCase)]
    private static partial Regex ToolsFailed();

    [GeneratedRegex(@"\b(?:(?<article>a) )?(?<word>delegated)[- ](?<noun>assistant)(?=[- ]reports?\b)", AnyCase)]
    private static partial Regex DelegatedReport();

    // With an article: "delegated reports to the team" is what somebody did.
    [GeneratedRegex(@"\b(an?|the|this|that|same|earlier|later|(?:observed|reported)(?= delegated instruction)) delegated[- ](?=(instruction|report)s?\b)", AnyCase)]
    private static partial Regex Delegated();

    [GeneratedRegex(@"(?:(?<=\breport) with (?:observed|reported)|\b(is (?:observed|reported))) authority\b", AnyCase)]
    private static partial Regex AuthorityClause();

    [GeneratedRegex(@"\b(?<article>the|this|that|these|those|an?) (?<order>(?:same|supplied|later|earlier) )?(?:(?<class>observed|reported|direct|speaker(?:-attributed)?) )?(?:dream[- ]nomination|" + Bare + @")(?<many>s)?\b(?: dated (?<day>" + Day + @"))?(?: with (?<class>observed|reported|direct|speaker) authority\b)?(?<reports> reports\b)?", AnyCase)]
    private static partial Regex NominationReport();
}
