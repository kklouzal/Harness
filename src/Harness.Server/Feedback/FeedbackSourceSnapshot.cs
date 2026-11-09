using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// The read-only copy of Harness's own source baked into the server image (docs/design/feedback.md section 7.3): the
/// server, the web client, the Cloak adapter and the documentation, as text files, at <see cref="DefaultRoot"/>, with
/// the commit they came from. The curator searches and reads it with two bounded tools. A path is only ever looked up in
/// the index built from the directory listing at start, never joined onto the file system, so no argument can name a
/// file outside the snapshot; symbolic links are not indexed.
/// </summary>
internal sealed class FeedbackSourceSnapshot
{
    internal const string DefaultRoot = "/usr/share/harness/source";
    internal const string RootSetting = "Feedback:SourceSnapshotPath";
    /// <summary>Written by the image build: the commit (from git archive's export-subst) and the file count.</summary>
    internal const string ManifestName = ".harness-source-snapshot";
    internal const string SearchTool = "search_source";
    internal const string ReadTool = "read_source";
    internal const int MaximumIndexedFiles = 10_000;
    internal const long MaximumFileBytes = 2 * 1024 * 1024;
    internal const int MaximumResults = 50;
    internal const int DefaultResults = 20;
    internal const int MaximumReadLines = 400;
    internal const int DefaultReadLines = 200;
    internal const int MaximumLineCharacters = 400;
    internal const int MaximumOutputBytes = 24 * 1024;
    internal static readonly TimeSpan SearchBudget = TimeSpan.FromSeconds(3);

    private readonly string root;
    private readonly Lazy<Index?> index;

    internal sealed record Index(IReadOnlyDictionary<string, string> Files, string? Commit);

    internal FeedbackSourceSnapshot(IConfiguration configuration) : this(configuration[RootSetting] ?? DefaultRoot) { }

    internal FeedbackSourceSnapshot(string root)
    {
        this.root = root;
        index = new Lazy<Index?>(Build, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal bool Available => index.Value is not null;
    internal string? Commit => index.Value?.Commit;
    internal int FileCount => index.Value?.Files.Count ?? 0;

    internal bool Exists(string path) => index.Value?.Files.ContainsKey(Normalize(path)) == true;

    private Index? Build()
    {
        if (!Directory.Exists(root)) return null;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            if (files.Count >= MaximumIndexedFiles) break;
            if (file.LinkTarget is not null || file.Length > MaximumFileBytes || file.Name == ManifestName) continue;
            var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal)) continue;
            files[relative] = file.FullName;
        }
        string? commit = null;
        var manifest = Path.Combine(root, ManifestName);
        if (File.Exists(manifest))
        {
            foreach (var line in File.ReadLines(manifest).Take(16))
                if (line.StartsWith("commit=", StringComparison.Ordinal) && line[7..].Trim() is { Length: 40 } value
                    && value.All(Uri.IsHexDigit)) commit = value.ToLowerInvariant();
        }
        return new(files, commit);
    }

    /// <summary>A path as the curator writes it: forward slashes, no leading ./ or /; anything else simply misses the index.</summary>
    internal static string Normalize(string path)
    {
        var normalized = path.Trim().Replace('\\', '/').TrimStart('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized;
    }

    internal static readonly HarnessToolDefinition SearchDefinition = new(SearchTool,
        "Search Harness's own source code and documentation (the exact deployed version): the server (src/Harness.Server), the " +
        "web client (web/src), the Cloak adapter (src/Harness.CloakAdapter) and docs. Returns matching lines with paths and " +
        "line numbers. Literal text by default; regex=true for a .NET regular expression without lookaround or backreferences.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", minLength = 1, maxLength = 200, description = "Text or pattern to find, e.g. a UI label, error message, route or identifier." },
                regex = new { type = "boolean", description = "Treat query as a regular expression. Default false." },
                path = new { type = "string", maxLength = 200, description = "Only paths starting with this prefix (e.g. web/src/ or docs/), or a glob such as *.tsx or src/Harness.Server/Feedback/*. Empty for all." },
                caseSensitive = new { type = "boolean", description = "Default false." },
                maxResults = new { type = "integer", minimum = 1, maximum = MaximumResults, description = $"Default {DefaultResults}." },
            },
            required = new[] { "query" },
            additionalProperties = false,
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition ReadDefinition = new(ReadTool,
        "Read lines of one Harness source or documentation file found with search_source, with line numbers.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                path = new { type = "string", minLength = 1, maxLength = 300, description = "The path exactly as search_source returned it." },
                startLine = new { type = "integer", minimum = 1, description = "First line, default 1." },
                lineCount = new { type = "integer", minimum = 1, maximum = MaximumReadLines, description = $"Lines to read, default {DefaultReadLines}, at most {MaximumReadLines}." },
            },
            required = new[] { "path" },
            additionalProperties = false,
        }), RequiresStrictArguments: false);

    internal sealed record SearchArguments(string Query, bool Regex, string? Path, bool CaseSensitive, int MaxResults);
    internal sealed record ReadArguments(string Path, int StartLine, int LineCount);

    private static string Failure(string error) => ModelInputJson.Serialize(new { status = "failed", error });

    internal static bool TryParseSearch(string json, out SearchArguments? arguments, out string? error)
    {
        arguments = null;
        if (!FeedbackToolArguments.TryParse(json, ["query", "regex", "path", "caseSensitive", "maxResults"], out var root, out error)) return false;
        using (root)
        {
            var element = root!.RootElement;
            if (!FeedbackToolArguments.String(element, "query", 1, 200, out var query, out error, required: true)
                || !FeedbackToolArguments.String(element, "path", 0, 200, out var path, out error)
                || !FeedbackToolArguments.Boolean(element, "regex", false, out var regex, out error)
                || !FeedbackToolArguments.Boolean(element, "caseSensitive", false, out var caseSensitive, out error)
                || !FeedbackToolArguments.Integer(element, "maxResults", DefaultResults, 1, MaximumResults, out var maxResults, out error))
                return false;
            arguments = new(query!, regex, string.IsNullOrWhiteSpace(path) ? null : path.Trim(), caseSensitive, maxResults);
            return true;
        }
    }

    internal static bool TryParseRead(string json, out ReadArguments? arguments, out string? error)
    {
        arguments = null;
        if (!FeedbackToolArguments.TryParse(json, ["path", "startLine", "lineCount"], out var root, out error)) return false;
        using (root)
        {
            var element = root!.RootElement;
            if (!FeedbackToolArguments.String(element, "path", 1, 300, out var path, out error, required: true)
                || !FeedbackToolArguments.Integer(element, "startLine", 1, 1, int.MaxValue, out var start, out error)
                || !FeedbackToolArguments.Integer(element, "lineCount", DefaultReadLines, 1, MaximumReadLines, out var count, out error))
                return false;
            arguments = new(path!, start, count);
            return true;
        }
    }

    private static Func<string, bool> PathFilter(string? filter)
    {
        if (filter is null) return _ => true;
        var normalized = Normalize(filter);
        if (!normalized.Contains('*') && !normalized.Contains('?'))
            return path => path.StartsWith(normalized, StringComparison.OrdinalIgnoreCase);
        // A glob: * within a path segment, ** across segments, ? one character. A bare *.ext matches at any depth.
        var pattern = Regex.Escape(normalized).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]").Replace("\u0001", ".*");
        var glob = new Regex((normalized.Contains('/') ? "^" : "(^|/)") + pattern + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        return path => glob.IsMatch(path);
    }

    internal string Search(SearchArguments arguments, CancellationToken cancellationToken)
    {
        if (index.Value is not { } current) return Failure("The source snapshot is not available in this deployment.");
        Func<string, bool> matches;
        if (arguments.Regex)
        {
            try
            {
                var regex = new Regex(arguments.Query, (arguments.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase)
                    | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
                matches = regex.IsMatch;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                return Failure("The regular expression is invalid or uses lookaround or backreferences, which are not supported. Use a simpler pattern or a literal query.");
            }
        }
        else
        {
            var comparison = arguments.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            matches = line => line.Contains(arguments.Query, comparison);
        }
        var filter = PathFilter(arguments.Path);
        var results = new List<object>();
        var bytes = 0;
        var searched = 0;
        var truncated = false;
        var clock = Stopwatch.StartNew();
        foreach (var (path, full) in current.Files.OrderBy(file => file.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!filter(path)) continue;
            if (clock.Elapsed > SearchBudget) { truncated = true; break; }
            searched++;
            var number = 0;
            try
            {
                foreach (var line in File.ReadLines(full))
                {
                    number++;
                    bool hit;
                    try { hit = matches(line); }
                    catch (RegexMatchTimeoutException) { hit = false; }
                    if (!hit) continue;
                    var text = line.Trim();
                    if (text.Length > MaximumLineCharacters) text = text[..MaximumLineCharacters] + "…";
                    bytes += Encoding.UTF8.GetByteCount(text) + path.Length + 32;
                    if (results.Count >= arguments.MaxResults || bytes > MaximumOutputBytes) { truncated = true; break; }
                    results.Add(new { path, line = number, text });
                }
            }
            catch (IOException) { continue; }
            if (truncated) break;
        }
        return ModelInputJson.Serialize(new
        {
            status = "ok",
            commit = current.Commit,
            matches = results,
            truncated,
            filesSearched = searched,
            note = results.Count == 0 ? "No match. Try a shorter literal, another spelling, or no path filter." : null,
        });
    }

    internal string Read(ReadArguments arguments, CancellationToken cancellationToken)
    {
        if (index.Value is not { } current) return Failure("The source snapshot is not available in this deployment.");
        var path = Normalize(arguments.Path);
        if (!current.Files.TryGetValue(path, out var full))
        {
            var name = path.Split('/')[^1];
            var similar = current.Files.Keys.Where(key => key.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase) || key == name).Take(5).ToArray();
            return ModelInputJson.Serialize(new
            {
                status = "failed",
                error = "That path is not in the source snapshot. Use a path exactly as search_source returned it.",
                similar,
            });
        }
        cancellationToken.ThrowIfCancellationRequested();
        string[] lines;
        try { lines = File.ReadAllLines(full); }
        catch (IOException) { return Failure("The file could not be read."); }
        if (arguments.StartLine > Math.Max(1, lines.Length))
            return Failure($"The file has {lines.Length} lines; startLine is past its end.");
        var text = new StringBuilder();
        var bytes = 0;
        var last = arguments.StartLine - 1;
        for (var at = arguments.StartLine - 1; at < lines.Length && at < arguments.StartLine - 1 + arguments.LineCount; at++)
        {
            var line = lines[at].Length > MaximumLineCharacters * 2 ? lines[at][..(MaximumLineCharacters * 2)] + "…" : lines[at];
            var entry = $"{at + 1}: {line}\n";
            bytes += Encoding.UTF8.GetByteCount(entry);
            if (bytes > MaximumOutputBytes) break;
            text.Append(entry);
            last = at + 1;
        }
        return ModelInputJson.Serialize(new
        {
            status = "ok",
            path,
            commit = current.Commit,
            startLine = arguments.StartLine,
            endLine = last,
            totalLines = lines.Length,
            text = text.ToString(),
            more = last < lines.Length ? $"Continue with startLine={last + 1}." : null,
        });
    }
}

/// <summary>Strict, bounded argument parsing shared by the curator's own tools (the web tools keep their own parsers).</summary>
internal static class FeedbackToolArguments
{
    internal const int MaximumBytes = 8192;

    internal static bool TryParse(string json, string[] fields, out JsonDocument? document, out string? error)
    {
        document = null;
        error = null;
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes) { error = "The arguments exceed 8 KiB."; return false; }
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 }); }
        catch (JsonException) { error = "The arguments must be valid JSON."; return false; }
        if (document.RootElement.ValueKind != JsonValueKind.Object) { error = "The arguments must be a JSON object."; document.Dispose(); document = null; return false; }
        foreach (var property in document.RootElement.EnumerateObject())
            if (!fields.Contains(property.Name, StringComparer.Ordinal))
            {
                error = $"Unknown field; accepted: {string.Join(", ", fields)}.";
                document.Dispose();
                document = null;
                return false;
            }
        return true;
    }

    internal static bool String(JsonElement root, string name, int minimum, int maximum, out string? value, out string? error, bool required = false)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            if (required) error = $"{name} is required.";
            return !required;
        }
        if (element.ValueKind != JsonValueKind.String) { error = $"{name} must be a string."; return false; }
        var text = element.GetString()!;
        if (text.Length < minimum || text.Length > maximum || !TextBounds.IsPersistable(text) || text.Contains('\0'))
        {
            error = $"{name} must be {minimum}–{maximum} characters.";
            return false;
        }
        value = text;
        return true;
    }

    internal static bool Boolean(JsonElement root, string name, bool fallback, out bool value, out string? error)
    {
        value = fallback;
        error = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { error = $"{name} must be true or false."; return false; }
        value = element.GetBoolean();
        return true;
    }

    internal static bool Integer(JsonElement root, string name, int fallback, int minimum, int maximum, out int value, out string? error)
    {
        value = fallback;
        error = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out value) || value < minimum || value > maximum)
        {
            error = $"{name} must be an integer from {minimum} to {maximum}.";
            value = fallback;
            return false;
        }
        return true;
    }
}
