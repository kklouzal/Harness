using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// One normalized project-check finding (root-relative path, 1-based line and column). The bounds and
/// severities are the project-check contract (ledger §A2) that the project-diagnostics view validates
/// and stores.
/// </summary>
internal sealed record ProjectCheckItem(string Path, int Line, int Column, string Severity, string Message, string Source, string? Code)
{
    internal const int MaximumPathCharacters = 1_024;
    internal const int MaximumMessageCharacters = 500;

    /// <summary>The bound of <c>Source</c> and <c>Code</c>.</summary>
    internal const int MaximumLabelCharacters = 100;

    /// <summary>The contract's severities ranked 0 (error) to 3 (hint); null for any other text.</summary>
    internal static int? SeverityRank(string severity) => severity switch
    {
        "error" => 0,
        "warning" => 1,
        "info" => 2,
        "hint" => 3,
        _ => null
    };
}

/// <summary>
/// The closed set of project-check output parsers (<c>project_checks[].output</c>;
/// docs/language-packs.md#project-checks). Each reads a tool's documented machine format where it
/// has one, or the GCC-style <c>file:line:col: severity: message [code]</c> lines. Parsers accept a
/// captured prefix: when the capture bound cut the output, every complete line or JSON value
/// before the cut is still read and the result is marked truncated by the caller. Severities are
/// normalized to <c>error</c>, <c>warning</c>, <c>info</c> and <c>hint</c>.
/// </summary>
internal static partial class LanguagePackCheckOutputs
{
    internal const string Gcc = "gcc";
    internal const string CargoJson = "cargo-json";
    internal const string GoVetJson = "go-vet-json";
    internal const string StaticcheckJson = "staticcheck-json";
    internal const string RuffJson = "ruff-json";
    internal const string EslintJson = "eslint-json";
    internal const string ShellcheckJson1 = "shellcheck-json1";
    internal const string Tsc = "tsc";

    internal static readonly string[] Names = [Gcc, CargoJson, GoVetJson, StaticcheckJson, RuffJson, EslintJson, ShellcheckJson1, Tsc];

    /// <summary>
    /// A parse: the findings (paths already root-relative; findings outside the root are counted in
    /// <c>OutsideRoot</c> and dropped), the files the tool reports it analysed when its format says
    /// so, and whether the tool's exit status is explained by its findings.
    /// </summary>
    internal sealed record Parsed(IReadOnlyList<ProjectCheckItem> Items, int OutsideRoot, int? AnalysedFiles, bool Malformed);

    /// <summary>
    /// The exit statuses that mean "findings reported" rather than "the tool failed" for each
    /// parser. A run is a success when it exits 0, or with one of these statuses and at least one
    /// parsed finding (inside or outside the root).
    /// </summary>
    internal static IReadOnlySet<int> FindingsExitCodes(string output) => output switch
    {
        // cargo exits 101 when a crate fails to compile; the errors are compiler messages.
        CargoJson => new HashSet<int> { 101 },
        // tsc: 1 = diagnostics reported, 2 = diagnostics reported and outputs skipped.
        Tsc => new HashSet<int> { 1, 2 },
        // Every other tool exits 1 when it reports problems (clang-tidy: compiler errors).
        _ => new HashSet<int> { 1 }
    };

    /// <summary>Whether this parser also reads the tool's standard error (go vet reports packages that do not compile there).</summary>
    internal static bool ReadsStandardError(string output) => output == GoVetJson;

    /// <summary>
    /// Parses a capture of standard output (<paramref name="data"/>) and, for parsers that read it,
    /// of standard error; <c>complete</c> is false when the capture bound cut the stream.
    /// <paramref name="relativeBase"/> is the root-relative directory the tool's relative paths are
    /// relative to (a compile-database entry's directory; see <see cref="RootRelative"/>), null for the root.
    /// The captures are this call's own: <see cref="JsonEscapes"/> repairs JSON ones in place.
    /// </summary>
    internal static Parsed Parse(string output, byte[] data, bool complete, string root, string source,
        byte[]? standardError = null, bool standardErrorComplete = true, string? relativeBase = null)
    {
        var context = new Context(root, source, relativeBase);
        if (output is not (Gcc or Tsc))
        {
            JsonEscapes.RepairSurrogates(data);
            JsonEscapes.RepairSurrogates(standardError);
        }
        try
        {
            switch (output)
            {
                case Gcc: ParseGcc(context, Lines(data, complete)); break;
                case CargoJson: ParseCargo(context, Lines(data, complete)); break;
                case GoVetJson:
                    ParseGoVet(context, data, complete);
                    if (standardError is not null) ParseGoVet(context, standardError, standardErrorComplete);
                    break;
                case StaticcheckJson: ParseStaticcheck(context, Lines(data, complete)); break;
                case RuffJson: ParseRuff(context, ArrayElements(data, complete, null)); break;
                case EslintJson: ParseEslint(context, ArrayElements(data, complete, null)); break;
                case ShellcheckJson1: ParseShellcheck(context, ArrayElements(data, complete, "comments")); break;
                case Tsc: ParseTsc(context, Lines(data, complete)); break;
                default: throw new InvalidOperationException("Unknown project-check output parser.");
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException
                                          or KeyNotFoundException or DecoderFallbackException)
        {
            return new Parsed(context.Items, context.OutsideRoot, context.AnalysedFiles, Malformed: true);
        }
        return new Parsed(context.Items, context.OutsideRoot, context.AnalysedFiles, Malformed: false);
    }

    private sealed class Context(string root, string source, string? relativeBase)
    {
        private readonly HashSet<ProjectCheckItem> _seen = [];
        internal List<ProjectCheckItem> Items { get; } = [];
        internal int OutsideRoot { get; private set; }
        internal int? AnalysedFiles { get; set; }
        internal string Source { get; } = source;

        // Duplicates (cargo reports a crate's warning once per target that compiles it) are dropped.
        internal void Add(string? path, long line, long column, string severity, string? message, string? source, string? code)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            if (RootRelative(root, path, relativeBase) is not { } relative)
            {
                OutsideRoot++;
                return;
            }
            var item = new ProjectCheckItem(relative, (int)Math.Clamp(line, 1, int.MaxValue), (int)Math.Clamp(column, 1, int.MaxValue),
                severity, Clip(message), string.IsNullOrEmpty(source) ? Source : source,
                string.IsNullOrEmpty(code) ? null : Clip(code, ProjectCheckItem.MaximumLabelCharacters));
            if (_seen.Add(item)) Items.Add(item);
        }
    }

    /// <summary>
    /// A tool path as a root-relative path: absolute paths must lie under the root, relative ones
    /// are taken from the root (where checks run) and may not leave it. Null for anything else.
    /// With <paramref name="relativeBase"/> (a root-relative directory, "" for the root) relative
    /// paths are taken from that directory instead and <c>..</c> segments are resolved lexically,
    /// as clang-tidy prints a compile command's own spelling relative to its entry's directory
    /// (<c>../src/x.cpp</c> from <c>build/</c>); the result still may not leave the root.
    /// </summary>
    internal static string? RootRelative(string root, string? path, string? relativeBase = null) =>
        Lexical(root, path, relativeBase) is { } normalized
        && LanguagePackManifest.IsSafeRelativePath(normalized, ProjectCheckItem.MaximumPathCharacters)
            ? normalized
            : null;

    /// <summary>The lexical root-relative form of <paramref name="path"/> ("" for the root itself), or null outside it.</summary>
    internal static string? Lexical(string root, string? path, string? relativeBase)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return null;
        if (path.StartsWith("file://", StringComparison.Ordinal)) path = Uri.UnescapeDataString(path["file://".Length..]);
        string relative;
        if (path[0] == '/')
        {
            var prefix = root.TrimEnd('/') + "/";
            if (path == prefix[..^1]) relative = "";
            else if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
            else relative = path[prefix.Length..];
        }
        else relative = string.IsNullOrEmpty(relativeBase) ? path : relativeBase + "/" + path;
        var segments = new List<string>();
        foreach (var segment in relative.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment == "..")
            {
                if (relativeBase is null || segments.Count == 0) return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return string.Join('/', segments);
    }

    // Tool text may hold NUL or unpaired surrogates, and a cut may split a pair: both are repaired so
    // the bounded text stays persistable (the view refuses a result with unpersistable text).
    internal static string Clip(string message, int maximum = ProjectCheckItem.MaximumMessageCharacters) =>
        TextBounds.Repair(TextBounds.Ellipsize(message.Trim(), maximum));

    // Complete lines only: a line cut by the capture bound is not read.
    private static IEnumerable<string> Lines(byte[] data, bool complete)
    {
        var length = data.Length;
        if (!complete)
        {
            var last = Array.LastIndexOf(data, (byte)'\n');
            length = last < 0 ? 0 : last + 1;
        }
        var text = Encoding.UTF8.GetString(data, 0, length);
        return text.Split('\n').Select(line => line.TrimEnd('\r'));
    }

    /// <summary>
    /// The elements of a JSON array (the document itself, or the named property of the document
    /// object), read one by one so that a capture cut mid-array still yields every complete
    /// element. Malformed complete input throws <see cref="JsonException"/>.
    /// </summary>
    internal static IEnumerable<JsonElement> ArrayElements(byte[] data, bool complete, string? property)
    {
        var elements = new List<JsonElement>();
        var reader = new Utf8JsonReader(data, isFinalBlock: complete, new JsonReaderState(new JsonReaderOptions { MaxDepth = 64 }));
        if (!reader.Read()) return complete ? throw new JsonException("The output is empty.") : elements;
        if (property is not null)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("The output is not a JSON object.");
            while (true)
            {
                if (!reader.Read()) return Incomplete(complete, elements);
                if (reader.TokenType == JsonTokenType.EndObject) throw new JsonException($"The output has no \"{property}\" array.");
                var name = reader.GetString();
                if (!reader.Read()) return Incomplete(complete, elements);
                if (name == property) break;
                if (!reader.TrySkip()) return Incomplete(complete, elements);
            }
        }
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("The output is not a JSON array.");
        while (true)
        {
            if (!reader.Read()) return Incomplete(complete, elements);
            if (reader.TokenType == JsonTokenType.EndArray) return elements;
            var probe = reader;
            if (!probe.TrySkip()) return Incomplete(complete, elements);
            using var document = JsonDocument.ParseValue(ref reader);
            elements.Add(document.RootElement.Clone());
        }
    }

    private static List<JsonElement> Incomplete(bool complete, List<JsonElement> elements) =>
        complete ? throw new JsonException("The output ends inside its JSON value.") : elements;

    private static JsonDocument? JsonLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{') return null;
        return JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : 1;

    private static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    // GCC/Clang style, also clang-tidy: "path:line[:col]: severity: message [code]". Notes are context
    // for the preceding finding and are not reported on their own.
    [GeneratedRegex(@"^(?<path>[^:\s][^:]*):(?<line>\d+):(?:(?<column>\d+):)?\s*(?<severity>fatal error|error|warning|remark|info|information|hint|note):\s*(?<message>.*?)(?:\s+\[(?<code>[A-Za-z0-9_.,+=-]+)\])?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex GccLine();

    private static void ParseGcc(Context context, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var match = GccLine().Match(line);
            if (!match.Success) continue;
            var severity = match.Groups["severity"].Value switch
            {
                "fatal error" or "error" => "error",
                "warning" => "warning",
                "note" => null,
                "hint" => "hint",
                _ => "info"
            };
            if (severity is null) continue;
            context.Add(match.Groups["path"].Value, Integer(match.Groups["line"].Value),
                match.Groups["column"].Success ? Integer(match.Groups["column"].Value) : 1, severity, match.Groups["message"].Value, null,
                match.Groups["code"].Success ? match.Groups["code"].Value : null);
        }
    }

    private static long Integer(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 1;

    // cargo --message-format=json: one JSON object per line; compiler messages carry rustc's
    // diagnostic (level, code, spans). Messages without a primary span (summaries such as
    // "N warnings emitted") are not findings.
    private static void ParseCargo(Context context, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            using var document = JsonLine(line);
            if (document is null || Text(document.RootElement, "reason") != "compiler-message") continue;
            var message = Child(document.RootElement, "message");
            var severity = Text(message, "level") switch
            {
                "error" or "error: internal compiler error" => "error",
                "warning" => "warning",
                _ => null
            };
            if (severity is null) continue;
            var spans = Child(message, "spans");
            if (spans.ValueKind != JsonValueKind.Array) continue;
            var primary = spans.EnumerateArray().FirstOrDefault(span =>
                Child(span, "is_primary").ValueKind == JsonValueKind.True);
            if (primary.ValueKind != JsonValueKind.Object) continue;
            var code = Text(Child(message, "code"), "code");
            context.Add(Text(primary, "file_name"), Number(primary, "line_start"), Number(primary, "column_start"), severity,
                Text(message, "message"), code?.StartsWith("clippy::", StringComparison.Ordinal) == true ? "clippy" : "rustc", code);
        }
    }

    // go vet -json (Go 1.27) writes one JSON object per package to standard output
    // ({"pkg": {"analyzer": [{"posn": "file:line:col", "message": ...}]}}); packages that do not
    // type-check are reported on standard error as "# pkg" and "vet: file:line:col: message" lines.
    // Either stream (or both interleaved, as older releases wrote) is read by the same scanner.
    [GeneratedRegex(@"^(?:vet: )?(?<path>[^:\s#][^:]*\.go):(?<line>\d+):(?:(?<column>\d+):)?\s*(?<message>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex GoErrorLine();

    [GeneratedRegex(@"^(?<path>.+):(?<line>\d+):(?<column>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex GoPosition();

    private static void ParseGoVet(Context context, byte[] data, bool complete)
    {
        var position = 0;
        while (position < data.Length)
        {
            if (data[position] == (byte)'{')
            {
                var reader = new Utf8JsonReader(data.AsSpan(position), isFinalBlock: complete,
                    new JsonReaderState(new JsonReaderOptions { MaxDepth = 64 }));
                if (!reader.Read()) return;
                var probe = reader;
                if (!probe.TrySkip())
                {
                    if (complete) throw new JsonException("go vet output ends inside a JSON object.");
                    return;
                }
                using (var document = JsonDocument.ParseValue(ref reader)) GoVetPackages(context, document.RootElement);
                position += (int)reader.BytesConsumed;
            }
            var end = Array.IndexOf(data, (byte)'\n', position);
            if (end < 0 && !complete) return;
            if (end < 0) end = data.Length;
            var line = Encoding.UTF8.GetString(data, position, end - position).TrimEnd('\r');
            var error = GoErrorLine().Match(line);
            if (error.Success)
                context.Add(error.Groups["path"].Value, Integer(error.Groups["line"].Value),
                    error.Groups["column"].Success ? Integer(error.Groups["column"].Value) : 1, "error", error.Groups["message"].Value,
                    "go", "compile");
            position = end + 1;
        }
    }

    private static void GoVetPackages(Context context, JsonElement packages)
    {
        if (packages.ValueKind != JsonValueKind.Object) throw new JsonException("go vet JSON is not an object of packages.");
        foreach (var package in packages.EnumerateObject())
        {
            if (package.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var analyzer in package.Value.EnumerateObject())
            {
                if (analyzer.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var finding in analyzer.Value.EnumerateArray())
                {
                    var position = GoPosition().Match(Text(finding, "posn") ?? "");
                    if (!position.Success) continue;
                    context.Add(position.Groups["path"].Value, Integer(position.Groups["line"].Value),
                        Integer(position.Groups["column"].Value), "warning", Text(finding, "message"), "go vet", analyzer.Name);
                }
            }
        }
    }

    // staticcheck -f json: one object per line {code, severity, location {file, line, column}, message}.
    // staticcheck labels every finding "error" unless configured otherwise; its findings are lints,
    // so only "compile" (the package does not type-check) stays an error. "ignored" is skipped.
    private static void ParseStaticcheck(Context context, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            using var document = JsonLine(line);
            if (document is null) continue;
            var item = document.RootElement;
            var code = Text(item, "code");
            var reported = Text(item, "severity");
            if (reported == "ignored") continue;
            var severity = code == "compile" ? "error" : reported == "info" ? "info" : "warning";
            var location = Child(item, "location");
            // A package that does not type-check is one "compile" finding without a location whose
            // message carries the compiler's "# package" header and "file:line:col: message" lines.
            if (code == "compile" && string.IsNullOrEmpty(Text(location, "file")))
            {
                foreach (var compilerLine in (Text(item, "message") ?? "").Split('\n'))
                {
                    var error = GoErrorLine().Match(compilerLine);
                    if (error.Success)
                        context.Add(error.Groups["path"].Value, Integer(error.Groups["line"].Value),
                            error.Groups["column"].Success ? Integer(error.Groups["column"].Value) : 1, "error",
                            error.Groups["message"].Value, "staticcheck", code);
                }
                continue;
            }
            context.Add(Text(location, "file"), Number(location, "line"), Number(location, "column"), severity, Text(item, "message"),
                "staticcheck", code);
        }
    }

    // ruff check --output-format json: an array of {code, message, filename, location {row, column}}.
    // A null code is a syntax error; every rule violation is a warning (ruff has no severities).
    private static void ParseRuff(Context context, IEnumerable<JsonElement> items)
    {
        foreach (var item in items)
        {
            var code = Text(item, "code");
            var location = Child(item, "location");
            context.Add(Text(item, "filename"), Number(location, "row"), Number(location, "column"), code is null ? "error" : "warning",
                Text(item, "message"), "ruff", code);
        }
    }

    // eslint -f json: an array of {filePath, messages [{ruleId, severity 1|2, fatal?, message, line, column}]}.
    // ESLint's "file ignored" notice (an explicitly named file matched an ignore pattern) is not a finding.
    private static void ParseEslint(Context context, IEnumerable<JsonElement> files)
    {
        var count = 0;
        foreach (var file in files)
        {
            count++;
            var path = Text(file, "filePath");
            var messages = Child(file, "messages");
            if (messages.ValueKind != JsonValueKind.Array) continue;
            foreach (var message in messages.EnumerateArray())
            {
                var rule = Text(message, "ruleId");
                var text = Text(message, "message");
                if (rule is null && text?.StartsWith("File ignored", StringComparison.Ordinal) == true) continue;
                var fatal = Child(message, "fatal").ValueKind == JsonValueKind.True;
                var severity = fatal || Number(message, "severity") == 2 ? "error" : "warning";
                context.Add(path, Number(message, "line"), Number(message, "column"), severity, text, "eslint", rule);
            }
        }
        context.AnalysedFiles = count;
    }

    // shellcheck -f json1: {"comments": [{file, line, column, level, code, message}]}.
    private static void ParseShellcheck(Context context, IEnumerable<JsonElement> comments)
    {
        foreach (var comment in comments)
        {
            var severity = Text(comment, "level") switch
            {
                "error" => "error",
                "warning" => "warning",
                "info" => "info",
                _ => "hint"
            };
            var code = Child(comment, "code").ValueKind == JsonValueKind.Number
                ? "SC" + Child(comment, "code").GetInt64().ToString(CultureInfo.InvariantCulture)
                : null;
            context.Add(Text(comment, "file"), Number(comment, "line"), Number(comment, "column"), severity, Text(comment, "message"),
                "shellcheck", code);
        }
    }

    // tsc --pretty false: "path(line,col): error TS2345: message", continuation lines indented. The path may hold
    // parentheses itself (Next.js route groups: "app/(shop)/page.tsx").
    [GeneratedRegex(@"^(?<path>\S.*?)\((?<line>\d+),(?<column>\d+)\): (?<severity>error|warning|message) TS(?<code>\d+): (?<message>.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex TscLine();

    private static void ParseTsc(Context context, IEnumerable<string> lines)
    {
        (string Path, long Line, long Column, string Severity, StringBuilder Message, string Code)? pending = null;
        void Flush()
        {
            if (pending is { } item)
                context.Add(item.Path, item.Line, item.Column, item.Severity, item.Message.ToString(), "tsc", item.Code);
            pending = null;
        }
        foreach (var line in lines)
        {
            var match = TscLine().Match(line);
            if (match.Success)
            {
                Flush();
                pending = (match.Groups["path"].Value, Integer(match.Groups["line"].Value), Integer(match.Groups["column"].Value),
                    match.Groups["severity"].Value switch { "error" => "error", "warning" => "warning", _ => "info" },
                    new StringBuilder(match.Groups["message"].Value), match.Groups["code"].Value);
            }
            else if (pending is { } current && line.StartsWith(' ') && current.Message.Length < ProjectCheckItem.MaximumMessageCharacters)
                current.Message.Append(' ').Append(line.Trim());
            else Flush();
        }
        Flush();
    }
}
