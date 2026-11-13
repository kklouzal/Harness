using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// One completed tool call as the procedure matcher sees it (docs/goals-and-skills.md "Procedure signatures"): its
/// tool, its core (the tool with its action, the program a command runs first, or the kind of file it touches), every
/// feature the call shows, the identifiers its arguments name, and whether it failed with which error words.
/// Deterministic and bounded: a call contributes at most <see cref="SkillProcedure.MaximumIdentifiers"/> identifiers.
/// </summary>
internal sealed record SkillToolStep(string Tool, string Core, IReadOnlySet<string> Features,
    IReadOnlySet<string> Identifiers, bool Failed, IReadOnlySet<string> ErrorTerms);

/// <summary>A signature step: the core a call must have, in order, and its weight (rarer cores weigh more).</summary>
internal sealed record SkillSignatureStep(string Core, double Weight);

/// <summary>A term with its weight (rarer terms weigh more).</summary>
internal sealed record SkillWeightedTerm(string Term, double Weight);

/// <summary>
/// A skill revision's procedure signature: the ordered tool cores its procedure performs, the identifiers that make it
/// this procedure rather than any use of the same tools (named both by the skill's text and by the calls it was learned
/// from), and the error words of the failures its pitfalls describe. Stored per revision (skill_signatures) and derived
/// again only when the derivation version or the owner's term weights change.
/// </summary>
internal sealed record SkillSignature(int Version, SkillSignatureStep[] Steps, SkillWeightedTerm[] Keywords, SkillWeightedTerm[] ErrorTerms)
{
    internal double StepWeight => Steps.Sum(step => step.Weight);
    internal double KeywordWeight => Keywords.Sum(term => term.Weight);
    internal bool Empty => Steps.Length == 0 && Keywords.Length == 0;
}

/// <summary>Where and how well a run's calls perform a signature.</summary>
internal sealed record SkillProcedureMatch(double Score, double StepCoverage, double KeywordCoverage, int Start, int End, int MatchedSteps)
{
    internal static readonly SkillProcedureMatch None = new(0, 0, 0, -1, -1, 0);
}

/// <summary>
/// Document frequencies of step features and identifiers over an owner's recent tool calls, the weights of signatures
/// and of error matching. Weight = ln(1 + N / df): a core every call has (exec running python3 in one project) weighs
/// little, a rare identifier (getBoundingClientRect) much.
/// </summary>
internal sealed class SkillTermWeights
{
    private readonly Dictionary<string, int> _frequency = new(StringComparer.Ordinal);
    internal int Documents { get; private set; }

    internal void Add(SkillToolStep step)
    {
        Documents++;
        foreach (var term in step.Features.Concat(step.Identifiers).Concat(step.ErrorTerms).Distinct(StringComparer.Ordinal))
            _frequency[term] = _frequency.GetValueOrDefault(term) + 1;
    }

    internal double Weight(string term) => Math.Log(1 + (Documents + 1.0) / (_frequency.GetValueOrDefault(term) + 1.0));

    internal int Frequency(string term) => _frequency.GetValueOrDefault(term);
}

internal static partial class SkillProcedure
{
    // Bumped when derivation or step extraction changes; stored signatures of an older version are derived again.
    internal const int Version = 1;
    internal const int MaximumSteps = 8;
    internal const int MaximumKeywords = 16;
    internal const int MaximumErrorTerms = 16;
    internal const int MaximumIdentifiers = 256;

    // Thresholds measured on the production replay (review/feature-audit-20261111/skills-delivery-r14.md): a match of
    // at least Candidate found 17 of 22 labelled cross-conversation recurrences (all four skills) at 31% precision; at
    // least Confirmed with a signature of MinimumConfirmedTerms steps and keywords, 3 of 3 were true. Below Confirmed a
    // match is a candidate the model must confirm before it promotes, counts as a miss or adds aliases.
    internal const double Candidate = 0.35;
    internal const double Confirmed = 0.7;
    internal const int MinimumConfirmedTerms = 5;

    internal static bool ConfirmedMatch(SkillSignature signature, SkillProcedureMatch match) =>
        match.Score >= Confirmed && signature.Steps.Length + signature.Keywords.Length >= MinimumConfirmedTerms;

    // Delivery floors measured on the labelled production replay (review/feature-audit-20261111/skills-precision-r14.md):
    // a skill is delivered when the run's latest calls perform its procedure to at least DeliveryFloor, or to at least
    // NominatedFloor when the task's words also selected it. Task words alone, without the calls, were relevant in
    // about one delivery in twenty-five.
    internal const double DeliveryFloor = 0.45;
    internal const double NominatedFloor = 0.25;

    private static int WindowLength(SkillSignature signature) => Math.Max(6, 3 * signature.Steps.Length);

    /// <summary>How well the latest calls perform the signature: <see cref="Match"/> over the last window only.</summary>
    internal static double Recent(SkillSignature signature, IReadOnlyList<SkillToolStep> calls) =>
        Match(signature, calls, Math.Max(0, calls.Count - WindowLength(signature))).Score;

    // Calls that run no procedure of their own: skill retrieval, memory and context bookkeeping, status polls.
    private static readonly HashSet<string> Bookkeeping = new(StringComparer.Ordinal)
    {
        SkillLookupTool.Name, SkillSaveTool.Name, "context_status", "context_compact", "memory_search", "memory_get", "memory_list",
        "memory_edit", "memory_write", "exec_status", "exec_history", "exec_cancel", "subagent_status", "subagent_wait",
        "cron_list", "ask_user",
    };

    private static readonly HashSet<string> ShellTools = new(StringComparer.Ordinal) { "exec", "exec_background", "exec_interactive" };

    // Shell words that do not say what a command does.
    private static readonly HashSet<string> ShellNoise = new(StringComparer.Ordinal)
    {
        "cd", "echo", "printf", "set", "export", "true", "false", "sleep", "then", "else", "fi", "do", "done", "for", "while",
        "if", "env", "time", "timeout", "sudo", "exit", "test", "local", "unset", "source", "eval", "exec", "nohup", "case", "esac",
    };

    // Identifiers too common in code and prose to say anything about a procedure. Weights handle the rest.
    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "this", "that", "with", "from", "into", "then", "than", "when", "what", "which", "will", "would", "should", "could",
        "have", "been", "were", "they", "them", "their", "there", "these", "those", "only", "also", "each", "every", "some",
        "more", "most", "such", "other", "after", "before", "about", "using", "used", "uses", "file", "files", "path", "line",
        "lines", "text", "true", "false", "null", "none", "const", "return", "function", "async", "await", "import", "print",
        "self", "else", "elif", "def", "class", "range", "len", "open", "read", "write", "string", "value", "values", "data",
        "result", "results", "output", "input", "error", "errors", "status", "name", "type", "list", "make", "need", "want",
        "check", "ensure", "step", "steps", "task", "work", "does", "done", "just", "like", "your", "user", "agent", "tool",
        "tools", "command", "commands", "argument", "arguments", "json", "http", "https", "localhost", "workspaces", "encoding",
        "utf8", "utf-8", "action", "code", "example", "e.g", "i.e", "first", "next", "last", "same", "new", "old", "current",
    };

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]{3,47}", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"\.([A-Za-z][A-Za-z0-9]{0,5})\b", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionPattern();

    [GeneratedRegex(@"(?:^|[\n;|&(]|&&|\|\||\$\()\s*(?:[A-Za-z_][A-Za-z0-9_]*=\S*\s+)*([A-Za-z0-9_./+-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CommandWordPattern();

    private static readonly HashSet<string> KnownExtensions = new(StringComparer.Ordinal)
    {
        "js", "mjs", "cjs", "ts", "tsx", "jsx", "py", "html", "htm", "css", "json", "md", "txt", "yml", "yaml", "toml", "sh",
        "cs", "rs", "go", "java", "c", "h", "cpp", "hpp", "sql", "xml", "csv", "png", "jpg", "jpeg", "gif", "svg", "webp",
        "wav", "mp3", "mp4", "pdf", "log", "lock", "ini", "cfg", "conf", "env",
    };

    internal static bool IsBookkeeping(string tool) => Bookkeeping.Contains(tool);

    /// <summary>
    /// A completed call from its stored or replayed parts. Status is the tool_executions status when known; otherwise the
    /// result's own "status"/"error" fields say whether it failed.
    /// </summary>
    internal static SkillToolStep Step(string tool, string? argumentsJson, string? command, string? status = null,
        string? error = null, string? stderr = null, string? result = null)
    {
        tool = string.IsNullOrWhiteSpace(tool) ? "unknown" : tool.Trim();
        var features = new HashSet<string>(StringComparer.Ordinal) { "t:" + tool };
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        string? action = null, program = null, extension = null;
        string? commandText = command;
        try
        {
            if (!string.IsNullOrWhiteSpace(argumentsJson) && argumentsJson.TrimStart().StartsWith('{'))
            {
                using var document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions { MaxDepth = 16 });
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.String) continue;
                    var value = property.Value.GetString()!;
                    switch (property.Name)
                    {
                        case "action" or "kind" or "mode" when value.Length <= 40: action ??= value.ToLowerInvariant(); break;
                        case "command" or "input" or "cmd": commandText = value; break;
                        case "path" or "from_path" or "to_path" or "file" or "url":
                            extension ??= Extension(value); AddIdentifiers(identifiers, value); break;
                        default: AddIdentifiers(identifiers, value); break;
                    }
                }
            }
        }
        catch (JsonException) { }
        if (ShellTools.Contains(tool) && !string.IsNullOrWhiteSpace(commandText))
        {
            foreach (Match match in CommandWordPattern().Matches(commandText.Length > 8192 ? commandText[..8192] : commandText))
            {
                var word = match.Groups[1].Value;
                var slash = word.LastIndexOf('/');
                if (slash >= 0) word = word[(slash + 1)..];
                word = word.ToLowerInvariant();
                if (word.Length is < 2 or > 32 || ShellNoise.Contains(word) || !char.IsLetter(word[0])) continue;
                features.Add("p:" + word);
                program ??= word;
            }
            foreach (Match match in ExtensionPattern().Matches(commandText.Length > 8192 ? commandText[..8192] : commandText))
            {
                var found = match.Groups[1].Value.ToLowerInvariant();
                if (KnownExtensions.Contains(found)) { features.Add("x:" + found); extension ??= found; }
            }
            AddIdentifiers(identifiers, commandText);
        }
        else if (!string.IsNullOrWhiteSpace(commandText) && commandText != tool) AddIdentifiers(identifiers, commandText);
        if (action is not null) features.Add("a:" + tool + ":" + action);
        if (extension is not null) features.Add("x:" + extension);
        var core = action is not null ? tool + ":" + action
            : program is not null ? tool + ":" + program
            : extension is not null ? tool + ":." + extension
            : tool;
        features.Add("c:" + core);
        var failed = status is not null
            ? status is not ("succeeded" or "pending" or "running")
            : ResultFailed(result);
        var errorTerms = new HashSet<string>(StringComparer.Ordinal);
        if (failed)
        {
            AddIdentifiers(errorTerms, error);
            AddIdentifiers(errorTerms, Tail(stderr, 1500));
            if (string.IsNullOrWhiteSpace(error) && string.IsNullOrWhiteSpace(stderr)) AddIdentifiers(errorTerms, Tail(result, 1500));
        }
        return new(tool, core, features, identifiers, failed, errorTerms);
    }

    private static string? Tail(string? text, int length) => text is null || text.Length <= length ? text : text[^length..];

    private static string? Extension(string value)
    {
        var match = ExtensionPattern().Match(value);
        while (match.Success)
        {
            var found = match.Groups[1].Value.ToLowerInvariant();
            if (KnownExtensions.Contains(found)) return found;
            match = match.NextMatch();
        }
        return null;
    }

    private static bool ResultFailed(string? result)
    {
        if (string.IsNullOrWhiteSpace(result) || !result.TrimStart().StartsWith('{')) return false;
        try
        {
            using var document = JsonDocument.Parse(result, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
                return status.GetString() is "failed" or "execution_failed" or "timed_out" or "malformed_arguments";
            return root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String;
        }
        catch (JsonException) { return false; }
    }

    internal static void AddIdentifiers(ISet<string> into, string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match match in IdentifierPattern().Matches(text.Length > 16384 ? text[..16384] : text))
        {
            if (into.Count >= MaximumIdentifiers) return;
            var word = match.Value.ToLowerInvariant();
            if (!CommonWords.Contains(word) && !word.All(char.IsDigit)) into.Add(word);
        }
    }

    internal static HashSet<string> Identifiers(string? text)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        AddIdentifiers(result, text);
        return result;
    }

    // The skill's own words: everything an agent reads in it.
    internal static string DocumentText(SkillDocument document) => string.Join('\n', new[] { document.Title, document.Summary, document.UseWhen }
        .Concat(document.Requires).Concat(document.Procedure).Concat(document.Avoid).Concat(document.Verify).Concat(document.CapabilityRequirements));

    /// <summary>
    /// Derives a revision's signature from its document and the tool calls it was learned from (none for a skill the
    /// owner wrote). Steps: the distinct cores of its non-bookkeeping source calls in order (a written skill's: the tools
    /// its text names, in order of mention). Keywords: identifiers its text and its source calls share (a written skill's:
    /// its code spans), rarest first. Error terms: the error words of failed source calls that its "Avoid" items or other
    /// text also name, and failing tools' error words its Avoid items quote.
    /// </summary>
    internal static SkillSignature Derive(SkillDocument document, IReadOnlyList<SkillToolStep> sources, SkillTermWeights weights,
        IReadOnlyCollection<string> knownTools)
    {
        var text = DocumentText(document);
        var words = Identifiers(text);
        var steps = new List<SkillSignatureStep>();
        foreach (var step in sources.Where(step => !IsBookkeeping(step.Tool)))
        {
            if (steps.Count >= MaximumSteps) break;
            if (steps.Any(existing => existing.Core == step.Core)) continue;
            steps.Add(new(step.Core, weights.Weight("c:" + step.Core)));
        }
        if (steps.Count == 0)
        {
            var lowered = text.ToLowerInvariant();
            foreach (var (tool, position) in knownTools.Where(tool => !IsBookkeeping(tool))
                .Select(tool => (tool, position: IndexOfWord(lowered, tool))).Where(item => item.position >= 0).OrderBy(item => item.position))
            {
                if (steps.Count >= MaximumSteps) break;
                steps.Add(new(tool, weights.Weight("t:" + tool)));
            }
        }
        var sourceWords = new HashSet<string>(sources.SelectMany(step => step.Identifiers), StringComparer.Ordinal);
        var tools = new HashSet<string>(knownTools.Concat(sources.Select(step => step.Tool)), StringComparer.Ordinal);
        var candidates = sources.Count > 0 ? words.Where(sourceWords.Contains) : CodeSpans(document).Where(words.Contains);
        var keywords = candidates.Where(word => !tools.Contains(word))
            .Select(word => new SkillWeightedTerm(word, weights.Weight(word)))
            .OrderByDescending(term => term.Weight).ThenBy(term => term.Term, StringComparer.Ordinal)
            .Take(MaximumKeywords).ToArray();
        var avoid = Identifiers(string.Join('\n', document.Avoid));
        var failureWords = new HashSet<string>(sources.Where(step => step.Failed).SelectMany(step => step.ErrorTerms), StringComparer.Ordinal);
        var errorTerms = failureWords.Where(word => words.Contains(word) && !tools.Contains(word))
            .Concat(avoid.Where(word => failureWords.Contains(word)))
            .Distinct(StringComparer.Ordinal)
            .Select(word => new SkillWeightedTerm(word, weights.Weight(word)))
            .OrderByDescending(term => term.Weight).ThenBy(term => term.Term, StringComparer.Ordinal)
            .Take(MaximumErrorTerms).ToArray();
        return new(Version, [.. steps], keywords, errorTerms);
    }

    private static int IndexOfWord(string text, string word)
    {
        var index = text.IndexOf(word, StringComparison.Ordinal);
        while (index >= 0)
        {
            var before = index == 0 || !(char.IsLetterOrDigit(text[index - 1]) || text[index - 1] == '_');
            var end = index + word.Length;
            var after = end == text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '_');
            if (before && after) return index;
            index = text.IndexOf(word, index + 1, StringComparison.Ordinal);
        }
        return -1;
    }

    private static IEnumerable<string> CodeSpans(SkillDocument document)
    {
        var text = DocumentText(document);
        var spans = new HashSet<string>(StringComparer.Ordinal);
        var start = text.IndexOf('`');
        while (start >= 0)
        {
            var end = text.IndexOf('`', start + 1);
            if (end < 0) break;
            AddIdentifiers(spans, text[(start + 1)..end]);
            start = text.IndexOf('`', end + 1);
        }
        return spans;
    }

    /// <summary>
    /// How well calls[from..to) perform the signature: the best window of the calls, scored as the weighted share of the
    /// signature's steps the window performs in order plus the weighted share of its keywords the window's calls name.
    /// A signature with neither scores 0. Windows are a few times the signature's length, so a long run's unrelated
    /// work elsewhere neither helps nor hurts.
    /// </summary>
    internal static SkillProcedureMatch Match(SkillSignature signature, IReadOnlyList<SkillToolStep> calls, int from = 0, int to = -1)
    {
        if (to < 0 || to > calls.Count) to = calls.Count;
        if (signature.Empty || from >= to) return SkillProcedureMatch.None;
        var total = signature.StepWeight + signature.KeywordWeight;
        if (total <= 0) return SkillProcedureMatch.None;
        var window = WindowLength(signature);
        var stride = Math.Max(1, window / 3);
        var best = SkillProcedureMatch.None;
        for (var start = from; start < to; start += stride)
        {
            var end = Math.Min(to, start + window);
            var (stepWeight, matched, first, last) = Align(signature.Steps, calls, start, end);
            var keywordWeight = 0.0;
            foreach (var keyword in signature.Keywords)
                for (var index = start; index < end; index++)
                    if (calls[index].Identifiers.Contains(keyword.Term)) { keywordWeight += keyword.Weight; break; }
            var score = (stepWeight + keywordWeight) / total;
            if (score > best.Score)
                best = new(score, signature.StepWeight > 0 ? stepWeight / signature.StepWeight : 0,
                    signature.KeywordWeight > 0 ? keywordWeight / signature.KeywordWeight : 0,
                    first >= 0 ? first : start, last >= 0 ? last : end - 1, matched);
            if (end == to) break;
        }
        return best;
    }

    // Weighted longest common subsequence of the signature's cores and the calls' cores.
    private static (double Weight, int Matched, int First, int Last) Align(SkillSignatureStep[] steps, IReadOnlyList<SkillToolStep> calls, int start, int end)
    {
        if (steps.Length == 0) return (0, 0, -1, -1);
        var length = end - start;
        var table = new double[steps.Length + 1, length + 1];
        for (var i = 1; i <= steps.Length; i++)
            for (var j = 1; j <= length; j++)
                table[i, j] = steps[i - 1].Core == calls[start + j - 1].Core
                    ? table[i - 1, j - 1] + steps[i - 1].Weight
                    : Math.Max(table[i - 1, j], table[i, j - 1]);
        var (si, sj, matched, first, last) = (steps.Length, length, 0, -1, -1);
        while (si > 0 && sj > 0)
        {
            if (steps[si - 1].Core == calls[start + sj - 1].Core && table[si, sj] == table[si - 1, sj - 1] + steps[si - 1].Weight)
            {
                matched++; first = start + sj - 1; if (last < 0) last = start + sj - 1; si--; sj--;
            }
            else if (table[si - 1, sj] >= table[si, sj - 1]) si--;
            else sj--;
        }
        return (table[steps.Length, length], matched, first, last);
    }

    /// <summary>
    /// Just-in-time trigger: the latest calls have begun this procedure. Its first two steps were performed in order
    /// among the last calls, the procedure is not yet complete there, and, when it has keywords, a call performing one
    /// of its steps names one of them (the tool with its arguments, not the tool alone). A signature of fewer than three
    /// steps has no such prefix; <see cref="Recent"/> delivers it. Measured on the replay
    /// (review/feature-audit-20261111/skills-precision-r14.md): one step, or a keyword on any call, fired more often
    /// for runs it did not help.
    /// </summary>
    internal static bool PrefixStarted(SkillSignature signature, IReadOnlyList<SkillToolStep> calls)
    {
        const int need = 2;
        if (signature.Steps.Length <= need || calls.Count == 0) return false;
        var window = Math.Max(6, 2 * signature.Steps.Length);
        var start = Math.Max(0, calls.Count - window);
        var next = 0;
        for (var index = start; index < calls.Count && next < signature.Steps.Length; index++)
            if (calls[index].Core == signature.Steps[next].Core) next++;
        if (next < need || next >= signature.Steps.Length) return false;
        if (signature.Keywords.Length == 0) return true;
        for (var index = start; index < calls.Count; index++)
            if (signature.Steps.Any(step => step.Core == calls[index].Core)
                && signature.Keywords.Any(keyword => calls[index].Identifiers.Contains(keyword.Term))) return true;
        return false;
    }

    /// <summary>
    /// Pitfall hit (the post-run pass's triage): a failed call whose error words include this skill's error terms
    /// (weighted share at least half, and at least two terms or one rare one), on a tool the procedure uses. Not a
    /// delivery trigger: on the replay it delivered a relevant skill in 7 of 27 firings.
    /// </summary>
    internal static bool ErrorMatches(SkillSignature signature, SkillToolStep failed)
    {
        if (!failed.Failed || signature.ErrorTerms.Length == 0) return false;
        if (signature.Steps.Length > 0 && !signature.Steps.Any(step => step.Core == failed.Core || step.Core.Split(':')[0] == failed.Tool)) return false;
        var total = signature.ErrorTerms.Sum(term => term.Weight);
        var matched = signature.ErrorTerms.Where(term => failed.ErrorTerms.Contains(term.Term) || failed.Identifiers.Contains(term.Term)).ToArray();
        return matched.Length > 0 && matched.Sum(term => term.Weight) >= 0.5 * total && (matched.Length >= 2 || matched[0].Weight >= 3);
    }
}
