using System.Text.RegularExpressions;

// Page text states knowledge, never how Harness came by it (docs/memory.md "Page wording"). Core records who established a
// block, with which authority and when, beside the text (MemoryWikiProvenance), but the curator copied those request fields
// into the prose: "According to a direct dream nomination (2026-12-12; evidence: user; unverified report), the user is …",
// "## Observed limits (Dream nomination, observed authority, effective …; toolsSucceeded=true; not independently verified)".
//
// Clean rewrites exactly those forms and nothing else: in new text before it is validated and reviewed, and once in the
// stored pages (CleanStoredPagesAsync, schema 65). It keeps what the reader needs: whose claim it is when a named person made
// it, "Observed" or "Reported" with the day, "not independently verified" and "(unverified report)". Code and HTML are left
// as written. The rules need Harness's own field names, so a page about nominations or evidence of another kind is unchanged,
// and one about Harness's own memory (Subject) loses only brackets and openers made of request fields.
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
        var about = Subject().IsMatch(markdown);
        named &= !about;
        var units = MemoryWikiBlocks.Parse(markdown);
        var changes = new Dictionary<int, string>();
        for (var index = 0; index < units.Count; index++)
        {
            var unit = units[index];
            if (unit.Key.StartsWith('\0') || unit.Text.Length > MaxUnitLength) continue;
            var text = unit.Heading ? Heading(unit.Text, about) : Body(unit.Text, named, about);
            if (text == unit.Text) continue;
            if (text.Length > 0 && (MemoryWikiBlocks.Parse(text) is not [var only] || only.Heading != unit.Heading)) continue;
            changes[index] = text;
        }
        var kept = Enumerable.Range(0, units.Count).Where(index => !changes.TryGetValue(index, out var text) || text.Length > 0).ToArray();
        if (changes.Count == 0 || kept.Length == 0) return null;
        var rewritten = MemoryCuratorChangeReview.Apply(markdown, units, changes, new Dictionary<int, List<string>>());
        var result = MemoryWikiBlocks.Parse(rewritten);
        return result.Count == kept.Length && result.Select((unit, index) => unit.Heading == units[kept[index]].Heading).All(same => same)
            ? new(rewritten, kept) : null;
    }

    private static string Heading(string text, bool about)
    {
        var direct = false;
        var cleaned = Parenthesis().Replace(text, match =>
        {
            if (Source.Read(match.Groups["in"].Value) is not { } source) return match.Value;
            direct |= source.Class == "direct";
            return Bracketed(match.Groups["space"].Value, source.Label(Led(text[..match.Index]), heading: true));
        });
        if (about) return cleaned == text ? text : cleaned.TrimEnd();
        cleaned = DirectNominationHeading().Replace(cleaned, "$1From the user");
        if (direct) cleaned = DirectHeading().Replace(cleaned, match => match.Groups[1].Value + Capital(match.Groups[2].Value));
        var named = NominationAdjective().Replace(cleaned, "");
        if (Led(named)) named = NominationNoun().Replace(named, "");
        if (named != cleaned) cleaned = RepeatedClass().Replace(named, match => Led(named[..match.Index]) ? $"({match.Groups[1].Value})" : match.Value);
        return cleaned == text ? text : cleaned.TrimEnd();
    }

    private static string Body(string text, bool named, bool about)
    {
        var cleaned = EvidenceLine().Replace(text, match => Source.Only(match.Groups["rest"].Value) ? "" : match.Value);
        cleaned = EvidenceSentence().Replace(cleaned, match => Source.Only(match.Groups["rest"].Value) ? "" : match.Value);
        if (string.IsNullOrWhiteSpace(cleaned)) return "";
        cleaned = AccordingTo().Replace(cleaned, match =>
        {
            var source = Source.Read(match.Groups["in"].Value, always: true)!;
            var next = match.Groups["next"].Value;
            var rest = Rest(cleaned, match);
            return match.Groups["class"].Value.ToLowerInvariant() switch
            {
                "observed" or "reported" => match.Groups["lead"].Value + Prefix(match.Groups["class"].Value, source) + next,
                "speaker" or "speaker-attributed" when source.Names is { } names && !names.Split(' ').Any(name =>
                    name.Length > 2 && (next + rest).Contains(name.Trim(','), StringComparison.OrdinalIgnoreCase)) =>
                    $"{match.Groups["lead"].Value}According to {names}, {next}",
                _ => match.Groups["lead"].Value + Capital(next, rest)
            };
        });
        cleaned = ClassOpener().Replace(cleaned, match => Mark().IsMatch(match.Groups["rest"].Value)
                && Source.Flat(match.Groups["rest"].Value) is { } source
            ? match.Groups["lead"].Value + Prefix(match.Groups["class"].Value, source).TrimEnd()
                + (match.Groups["lead"].Value.EndsWith("**", StringComparison.Ordinal) ? "**" : "")
            : match.Value);
        cleaned = ReportSays().Replace(cleaned, match =>
        {
            var source = Source.Read(match.Groups["in"].Value, always: true)!;
            var kind = match.Groups["class"].Value;
            return match.Groups["lead"].Value + Prefix(kind.Length == 0 ? "reported" : kind, source) + match.Groups["next"].Value;
        });
        cleaned = NominationSays().Replace(cleaned, match =>
        {
            if (!named) return match.Value;
            var kind = match.Groups["class"].Value.ToLowerInvariant();
            var next = match.Groups["next"].Value;
            var rest = Rest(cleaned, match);
            // Without "that" the verb can belong to the sentence ("reports the modules as completed").
            return match.Groups["lead"].Value + (kind is "observed" or "reported" || !match.Groups["that"].Success
                    || kind.Length == 0 && !Qualified().IsMatch(rest)
                ? Prefix(kind.Length == 0 ? "reported" : kind, Source.Read(match.Groups["day"].Value, always: true)!) + next : Capital(next, rest));
        });
        if (named)
        {
            cleaned = NominationLabel().Replace(cleaned, "$1$2");
            cleaned = AlsoReports().Replace(cleaned, "; ");
        }
        cleaned = Parenthesis().Replace(cleaned, match =>
        {
            if (Source.Read(match.Groups["in"].Value) is not { } source) return match.Value;
            var line = cleaned[Math.Min(match.Index, cleaned.LastIndexOf('\n', Math.Max(0, match.Index - 1)) + 1)..match.Index];
            // Its own sentence says so, or the statement opens with it; an earlier sentence can be about another claim.
            var led = ClassLead().IsMatch(line) || Led(line[(SentenceEnd().Matches(line).LastOrDefault() is { } end ? end.Index : 0)..]);
            return Bracketed(match.Groups["space"].Value, source.Label(led, heading: false, DirectLead().IsMatch(line)));
        });
        cleaned = ProvenanceLine().Replace(cleaned, match => Mark().IsMatch(match.Groups["rest"].Value)
                && Source.Flat(match.Groups["rest"].Value) is { } source
            ? source.Qualifier is null ? "" : LeadMarker().Match(match.Value).Value + Capital(source.Qualifier, "") + "."
            : match.Value);
        cleaned = ClaimsFrom().Replace(cleaned, match => $"{match.Groups[1].Value} claims from {match.Groups[2].Value}, not independently verified");
        if (!about)
        {
            cleaned = ClaimAdjective().Replace(cleaned, "$1 ");
            cleaned = ClaimNoun().Replace(cleaned, match => match.Groups[1].Value + (match.Groups[2].Length > 0 ? " claims" : " claim"));
        }
        cleaned = VerifiedBeyond().Replace(cleaned, "$1");
        cleaned = ToolsClause().Replace(cleaned, "");
        cleaned = ToolsFailed().Replace(cleaned, "$1 no successful tool call");
        if (!about) cleaned = Delegated().Replace(cleaned, match => match.Groups[1].Length == 0 ? "" : match.Groups[1].Value + (match.Groups[2].Value.Length > 0 ? "n " : " "));
        if (named)
            cleaned = NominationReport().Replace(cleaned, match =>
            {
                var order = match.Groups["order"].Value;
                var article = match.Groups["article"].Value;
                if (match.Groups["many"].Length > 0) return $"{article} {order}reports";
                if (article is "A" or "An" or "a" or "an") article = article[..1] + (order == "earlier " ? "n" : "");
                return $"{article} {order}report" + (match.Groups["day"].Success ? " from " + match.Groups["day"].Value : "");
            });
        cleaned = AuthorityClause().Replace(cleaned, "$1");
        return string.IsNullOrWhiteSpace(cleaned) || !cleaned.Any(char.IsLetterOrDigit) ? "" : cleaned == text ? text : cleaned.TrimEnd();
    }

    private static string Rest(string text, Match match)
    {
        var end = text.IndexOf('\n', match.Index + match.Length);
        return text[(match.Index + match.Length)..(end < 0 ? text.Length : end)];
    }

    // "Observed 2026-12-23 (not independently verified): "
    private static string Prefix(string kind, Source source) =>
        (kind.StartsWith("observed", StringComparison.OrdinalIgnoreCase) ? "Observed" : "Reported")
        + (source.Day is { } day ? " " + day : "") + (source.Qualifier is { } qualifier ? $" ({qualifier})" : "") + ": ";

    private static string Bracketed(string space, string label) => label.Length == 0 ? "" : $"{(space.Length == 0 ? "" : " ")}({label})";

    // An ordinary word only: an identifier such as v1-hardening keeps its spelling.
    private static string Capital(string text, string rest = "") =>
        PlainWord().IsMatch(text + rest) ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    // Whether the text before a bracket already says it is an observation or a report.
    private static bool Led(string text) => ClassWord().IsMatch(text);

    // What a bracket or opener of request fields says: the authority class, the day, the qualifier, the participants named and
    // the parts that are no request field.
    private sealed record Source(string? Class, string? Day, string? Qualifier, string? Names, IReadOnlyList<string> Other)
    {
        // Null when the text names no request field (unless always).
        internal static Source? Read(string text, bool always = false)
        {
            var kinds = new List<string>();
            var qualifiers = new List<string>();
            var other = new List<string>();
            var days = new List<string>();
            string? effective = null, names = null;
            var fields = 0;
            foreach (var segment in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var people = Participants().Match(segment);
                if (people.Success)
                {
                    fields++;
                    if (people.Groups["names"].Success) names ??= people.Groups["names"].Value.Trim();
                    continue;
                }
                foreach (var part in segment.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var item = part.Replace("\x60", "", StringComparison.Ordinal);
                    if (QualifierItem().Match(item) is { Success: true } qualifier)
                    {
                        if (!qualifiers.Contains(qualifier.Groups[1].Value.ToLowerInvariant())) qualifiers.Add(qualifier.Groups[1].Value.ToLowerInvariant());
                        continue;
                    }
                    if (!FieldItem().IsMatch(item))
                    {
                        other.Add(DecisionTime().Replace(DayTime().Replace(part, "$1"), "$1"));
                        continue;
                    }
                    fields++;
                    foreach (Match kind in KindWord().Matches(item)) if (!kinds.Contains(kind.Value.ToLowerInvariant())) kinds.Add(kind.Value.ToLowerInvariant());
                    if (kinds.Count == 0 && UserWord().IsMatch(item)) kinds.Add("direct");
                    if (kinds.Count == 0 && ReportWord().IsMatch(item)) kinds.Add("report");
                    foreach (Match day in DayTime().Matches(item))
                    {
                        days.Add(day.Groups[1].Value);
                        if (item.Contains("effective", StringComparison.OrdinalIgnoreCase)) effective ??= day.Groups[1].Value;
                    }
                }
            }
            if (!always && (fields == 0 || !Mark().IsMatch(text))) return null;
            if (kinds.Count > 1) kinds.Remove("report");
            var claimed = kinds.Where(kind => kind is "observed" or "reported").ToArray();
            var type = claimed.Length > 0 ? string.Join('/', claimed) : kinds.Contains("report") ? "reported"
                : kinds.Contains("speaker") ? "speaker" : kinds.Contains("direct") ? "direct" : null;
            return new(type, effective ?? days.LastOrDefault(), type == "direct" ? null : qualifiers.FirstOrDefault(), names, other);
        }

        // The same for text whose brackets are part of it; null when anything in it is no request field or qualifier.
        internal static Source? Flat(string text) =>
            Read(text.Replace("**", "", StringComparison.Ordinal).Replace('(', ';').Replace(')', ';'), always: true) is { Other.Count: 0 } source ? source : null;

        internal static bool Only(string text) => Flat(text) is not null && Mark().IsMatch("evidence: " + text);

        internal string Label(bool led, bool heading, bool dated = false)
        {
            var parts = new List<string>();
            var claimed = Class is not (null or "direct" or "speaker");
            var label = string.Join(' ', new[] { claimed && !led ? Class : null, claimed || dated || Class is null || Class != "direct" && heading ? Day : null }.OfType<string>());
            if (label.Length > 0) parts.Add(label);
            parts.AddRange(Other);
            // A heading that says "observed" or "reported" needs no second qualifier; a statement keeps its own.
            if (Qualifier is not null && !heading) parts.Add(Qualifier);
            return string.Join(", ", parts).TrimEnd('.');
        }
    }

    private const string Day = @"[0-9]{4}-[0-9]{2}-[0-9]{2}";
    private const string Time = @"(?:T[0-9:.]+Z?)?";
    private const string LeadText = @"^(?<lead>[ \t]*(?:(?:[-*+]|[0-9]{1,9}[.)])[ \t]+)?(?:\*\*)?)";
    private const RegexOptions Lines = RegexOptions.Multiline | RegexOptions.CultureInvariant;
    private const RegexOptions AnyCase = Lines | RegexOptions.IgnoreCase;

    // Names only Harness's requests have. In a text that holds one, a bare "the nomination" is a request too.
    [GeneratedRegex(@"dream[- ](?:nomination|note)s?\b|\b(?:observed|reported|direct|speaker) authority\b|\bauthority (?:observed|reported|direct)\b|\b(?:observed|reported|direct|speaker-attributed)(?: user)? nominations?\b|tools? ?succeeded|\bdelegated[- ](?:assistant|instruction|report)", AnyCase)]
    private static partial Regex FieldNames();

    // A text about Harness's own memory: there "a Dream nomination" is the subject, not the request behind a statement.
    [GeneratedRegex(@"\b(?:memory|Wiki) curator\b|\b(?:Dreaming|curator|curated)\b[^\n]*\bnominations?\b|\bnominations?\b[^\n]*\b(?:Dreaming|curator|curated)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Subject();

    // Forms that request fields take without such a name. A text with neither is not looked at further.
    [GeneratedRegex(@"\b(?:observed|reported)\b[^()\n]*\beffective " + Day + @"|\(effective " + Day + @"T|\(source: dream\b|^[ \t]*(?:[-*+][ \t]+)?(?:\*\*)?evidence\b", AnyCase)]
    private static partial Regex FieldForms();

    // Field names that make a bracket Harness's: other brackets stay.
    [GeneratedRegex(@"\bdream\b|\bnominations?\b|\bauthority\b|tools? ?succeeded|\bdelegated\b|\bsame (?:observed|reported)\b|\bevidence\b|\beffective " + Day + @"T|\b(?:observed|reported|direct|report)\b.*\beffective " + Day, AnyCase | RegexOptions.Singleline)]
    private static partial Regex Mark();

    [GeneratedRegex(@"(?<space>(?<!\])[ \t]*)\((?<in>[^()\n]*(?:\([^()\n]*\)[^()\n]*)*)\)", Lines)]
    private static partial Regex Parenthesis();

    // One part of a bracket made only of request field words, days and times. Atomic: a word has one reading, so no text is slow.
    [GeneratedRegex(@"\A(?>(?:same|later|earlier|one|two|both|and|or|an?|the|at|on|in|from|by|with|dream|nominations?|notes?|observed|reported|direct|speaker(?:-attributed)?|user|assistant(?:-report)?|delegated(?:-report)?|reports?|instructions?|messages?|evidence|authority|effective|times?|timestamps?|tools?|succeeded|toolsSucceeded|true|false|success|internal|continuation|harness|events|appended|qualification|retained|source|where|that|" + Day + @"T?[0-9:.]*Z?|[0-9]{1,2}:[0-9]{2}(?::[0-9.]+)?Z?)(?!\w)|[\s/=–:.&-])+\z", AnyCase)]
    private static partial Regex FieldItem();

    [GeneratedRegex(@"\A(?:evidence:? )?(?:.*\band )?(?:(?:the )?owner in group .+|(?<names>[^;:]+?) as (?:a )?group participants?\b.*)\z", AnyCase)]
    private static partial Regex Participants();

    [GeneratedRegex(@"\A((?:not independently verified|unverified report|unverified))\b(?: (?:here|in this batch|beyond .+))?\.?\z", AnyCase)]
    private static partial Regex QualifierItem();

    [GeneratedRegex(@"\b(?:observed|reported|direct|speaker)\b", AnyCase)]
    private static partial Regex KindWord();

    [GeneratedRegex(@"\buser\b", AnyCase)]
    private static partial Regex UserWord();

    [GeneratedRegex(@"\A[A-Za-z]+(?:[-/'’][A-Za-z]+)*(?:[\s,:]|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex PlainWord();

    [GeneratedRegex(@"^\W*(?:later |earlier )?(?:observed|reported)\b", AnyCase)]
    private static partial Regex ClassLead();

    [GeneratedRegex(@"[.!?](?:\s|\z)", Lines)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^\W*direct\b", AnyCase)]
    private static partial Regex DirectLead();

    [GeneratedRegex(@"\bdirect (user decision) effective\b", AnyCase)]
    private static partial Regex DecisionTime();

    [GeneratedRegex(@"\b(?:assistant|instructions?|reports?|assistant-report)\b", AnyCase)]
    private static partial Regex ReportWord();

    [GeneratedRegex("(" + Day + ")" + Time, Lines)]
    private static partial Regex DayTime();

    [GeneratedRegex(@"\b(?:observed|reported|reportedly)\b", AnyCase)]
    private static partial Regex ClassWord();

    [GeneratedRegex(@"\b(?:observed|reported|unverified|verified|attributed)\b", AnyCase)]
    private static partial Regex Qualified();

    [GeneratedRegex(@"^(#{1,6}[ \t]+)direct user nominations?\b", AnyCase)]
    private static partial Regex DirectNominationHeading();

    [GeneratedRegex(@"^(#{1,6}[ \t]+)direct (\S+)", AnyCase)]
    private static partial Regex DirectHeading();

    [GeneratedRegex(@"\bdream[- ](?:nomination|note)s?[- ](?=\w)", AnyCase)]
    private static partial Regex NominationAdjective();

    [GeneratedRegex(@"[ \t]+nominations?(?=[ \t]*(?:$|\())|\bnominations? and (?=\w)", AnyCase)]
    private static partial Regex NominationNoun();

    [GeneratedRegex(@"\((?:observed|reported), (" + Day + @")\)", AnyCase)]
    private static partial Regex RepeatedClass();

    [GeneratedRegex(@"^[ \t]*(?:(?:[-*+]|[0-9]{1,9}[.)])[ \t]+)?(?:\*\*)?evidence(?:\*\*)?:(?:\*\*)?[ \t]*(?<rest>[^\n]*)(?:\n|\z)", AnyCase)]
    private static partial Regex EvidenceLine();

    [GeneratedRegex(@"(?<=[.!?)])[ \t]+evidence: (?<rest>[^\n]*?)\.?[ \t]*$", AnyCase)]
    private static partial Regex EvidenceSentence();

    [GeneratedRegex(LeadText + @"according to an? (?:(?<class>direct|speaker-attributed|speaker|observed|reported) )?(?:dream[- ](?:nomination|note)|nomination)(?: \((?<in>[^()\n]*)\))?,? (?<next>\S)", AnyCase)]
    private static partial Regex AccordingTo();

    // "Observed/reported by delegated assistant report (tools succeeded) at …: "
    [GeneratedRegex(LeadText + @"(?<class>observed/reported|reported/observed|observed|reported)(?<rest>(?:[^:\n]|(?<=[0-9]):(?=[0-9])|(?<=evidence):)*):(?:\*\*)?(?=\s)", AnyCase)]
    private static partial Regex ClassOpener();

    [GeneratedRegex(LeadText + @"an? (?:(?<class>observed|reported) assistant[- ]report \((?<in>[^()\n]*(?:succeeded|delegated)[^()\n]*)\)|(?:(?<class>observed|reported) )?delegated assistant[- ]report(?: \((?<in>[^()\n]*)\))?) (?:states|says|reports)(?: that,?)? (?<next>\S)", AnyCase)]
    private static partial Regex ReportSays();

    [GeneratedRegex(LeadText + @"(?:the|this|an?) (?:same |supplied )?(?:(?<class>observed|reported|direct) )?(?:dream[- ](?:nomination|note)|nomination)(?: dated (?<day>" + Day + @"))? (?:reports|states|says|records)(?<that> that,?)? (?<next>\S)", AnyCase)]
    private static partial Regex NominationSays();

    [GeneratedRegex(@"^([ \t]*(?:[-*+][ \t]+)?\*\*)nomination \((" + Day + @")\)(?=:\*\*)", AnyCase)]
    private static partial Regex NominationLabel();

    [GeneratedRegex(@"; it also reports (?:that )?", AnyCase)]
    private static partial Regex AlsoReports();

    [GeneratedRegex(LeadText + @"(?:observed/reported|observed|reported)(?<rest>[^\n]*)$", AnyCase)]
    private static partial Regex ProvenanceLine();

    [GeneratedRegex(@"^[ \t]*(?:(?:[-*+]|[0-9]{1,9}[.)])[ \t]+)?", Lines)]
    private static partial Regex LeadMarker();

    [GeneratedRegex(@"\b(observed|reported) dream[- ]nominations effective (" + Day + @")[^;\n]*;(?:[^;\n]*;)* not independently verified", AnyCase)]
    private static partial Regex ClaimsFrom();

    [GeneratedRegex(@"\b(observed|reported) (?:(?:delegated[- ])?(?:assistant[- ])?report/)?(?:(?:dream-nomination|delegated-report|delegated assistant-report|assistant-report) (?=\w)|(?:dream nominations?|delegated (?:assistant )?report) (?=(?:claim|fact|lesson|contrast|limitation|detail|finding|result)s?\b))", AnyCase)]
    private static partial Regex ClaimAdjective();

    [GeneratedRegex(@"\b(observed|reported) (?:dream[- ])?nomination(s)?\b", AnyCase)]
    private static partial Regex ClaimNoun();

    [GeneratedRegex(@"\b(not independently verified) (?:in this batch|beyond the (?:reported tools?(?: success)?|nomination))", AnyCase)]
    private static partial Regex VerifiedBeyond();

    [GeneratedRegex(@"(?:[;,] (?:the report notes )?| with )\x60?toolsSucceeded ?[=:]? ?(?:true|false)\x60?(?=[.;,)]|$)", AnyCase)]
    private static partial Regex ToolsClause();

    [GeneratedRegex(@"\b(had) \x60?toolsSucceeded ?[=:]? ?false\x60?", AnyCase)]
    private static partial Regex ToolsFailed();

    [GeneratedRegex(@"\b(?:(a) )?delegated[- ](?=(assistant[- ]reports?|instructions?)\b|reports?\b)", AnyCase)]
    private static partial Regex Delegated();

    [GeneratedRegex(@"(?:(?<=\breport) with (?:observed|reported|direct)|\b(is (?:observed|reported))) authority\b", AnyCase)]
    private static partial Regex AuthorityClause();

    [GeneratedRegex(@"\b(?<article>the|this|that|these|those|an?) (?<order>(?:same|supplied|later|earlier) )?(?:(?:observed|reported|direct) )?(?:dream[- ](?:nomination|note)|nomination)(?<many>s)?\b(?: dated (?<day>" + Day + @"))?", AnyCase)]
    private static partial Regex NominationReport();
}
