using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Model-facing language tools (<c>diagnostics</c>, <c>code_navigate</c>). They are advertised only
/// while at least one language pack is installed (<see cref="LanguagePackStore.AvailableSql"/>), the
/// same conditional pattern as the Cloak tools: installing or removing the first/last pack changes
/// the catalogue and therefore continuation fingerprints once, at that rare admin event, instead
/// of every conversation paying for two tools that can only answer "no language server".
/// </summary>
internal static class LanguageTools
{
    internal const string DiagnosticsName = "diagnostics";
    internal const string NavigateName = "code_navigate";
    internal const int MaximumArgumentsBytes = 4_096;
    internal const int DefaultLimit = 50;
    internal const int MaximumLimit = 200;
    internal static readonly string[] Actions = LanguageServerEndpoints.Actions;
    internal static readonly string[] Severities = ["error", "warning", "all"];
    internal const string FileScope = "file";
    internal const string ProjectScope = "project";
    internal static readonly string[] Scopes = [FileScope, ProjectScope];
    internal const int MaximumCursorLength = 2_048;

    internal static readonly HarnessToolDefinition DiagnosticsToolDefinition = new(DiagnosticsName,
        "Current compiler/type-checker problems from the installed language servers: check a source file after " +
        "edits made outside file_edit (for example by exec or a generator), or list the problems the servers know " +
        "for a directory. file_edit and file_create already report a diagnostics delta for the file they changed. " +
        "A file path opens and analyses that file (bounded wait); a directory or no path lists files already " +
        "analysed in this workspace, which is not a whole-project build: run the project's build or type checker " +
        "with exec for that. A starting server reports status starting; retry shortly. In coding conversations, " +
        "scope project returns Harness's cached whole-project analysis (project checks plus the servers' known " +
        "problems) with its freshness, paged by cursor; it never waits for an analysis (refresh starts one).",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                scope = new { type = "string", @enum = Scopes, description = "file (default): the language servers, as described. project: the cached project analysis (coding conversations)." },
                path = new { type = "string", minLength = 1, maxLength = 1024, description = "Workspace-relative file or directory. Omit for every analysed file." },
                severity = new { type = "string", @enum = Severities, description = "Minimum severity: error, warning (errors and warnings) or all (default)." },
                limit = new { type = "integer", minimum = 1, maximum = MaximumLimit, description = $"Maximum problems returned, default {DefaultLimit}." },
                cursor = new { type = "string", minLength = 1, maxLength = MaximumCursorLength, description = "project scope: next_cursor of the previous page." },
                refresh = new { type = "boolean", description = "project scope: start a new analysis unless the cache is already complete for the current files." }
            },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly HarnessToolDefinition NavigateToolDefinition = new(NavigateName,
        "Semantic code navigation through the installed language server: definition (go to where a symbol is " +
        "defined), references (every use), symbols (outline of a file, or workspace search with query), hover " +
        "(type and documentation), rename_preview (the edits a rename would make, as per-file diffs; nothing is " +
        "changed, apply them with file_edit). line and column are 1-based (column counts characters) and point " +
        "at the symbol, e.g. from file_read line_numbers. Prefer file_search for plain text matches.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = Actions, description = "definition, references, symbols, hover or rename_preview." },
                path = new { type = "string", minLength = 1, maxLength = 1024, description = "Workspace-relative source file." },
                line = new { type = "integer", minimum = 1, description = "1-based line of the symbol (all actions except symbols)." },
                column = new { type = "integer", minimum = 1, description = "1-based character column inside the symbol name (default 1)." },
                new_name = new { type = "string", minLength = 1, maxLength = 256, description = "rename_preview only: the new identifier." },
                query = new { type = "string", minLength = 1, maxLength = 256, description = "symbols only: search workspace symbols by name instead of outlining path." }
            },
            required = new[] { "action", "path" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly IReadOnlyList<HarnessToolDefinition> Definitions =
        Array.AsReadOnly(new[] { DiagnosticsToolDefinition, NavigateToolDefinition });

    internal static bool IsKnown(string name) => name is DiagnosticsName or NavigateName;

    internal sealed record DiagnosticsArguments(string? Path, string Severity, int Limit, string Scope = FileScope, string? Cursor = null,
        bool Refresh = false);

    internal sealed record NavigateArguments(string Action, string Path, int Line, int Column, string? NewName, string? Query);

    internal static bool TryParseDiagnosticsArguments(string json, out DiagnosticsArguments? arguments, out string? error)
    {
        arguments = null;
        if (!TryOpen(json, DiagnosticsName, ["path", "severity", "limit", "scope", "cursor", "refresh"], out var root, out error)) return false;
        using (root)
        {
            var value = root!.RootElement;
            if (!OptionalString(value, "path", 1024, out var path, out error)
                || !OptionalString(value, "severity", 16, out var severity, out error)
                || !OptionalString(value, "scope", 16, out var scope, out error)
                || !OptionalString(value, "cursor", MaximumCursorLength, out var cursor, out error)) return Fail(DiagnosticsName, ref error);
            if (scope is not null && !Scopes.Contains(scope, StringComparer.Ordinal))
            {
                error = "scope must be file or project";
                return Fail(DiagnosticsName, ref error);
            }
            var refresh = false;
            if (value.TryGetProperty("refresh", out var refreshValue))
            {
                if (refreshValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "refresh must be true or false";
                    return Fail(DiagnosticsName, ref error);
                }
                refresh = refreshValue.GetBoolean();
            }
            if (scope != ProjectScope && (cursor is not null || refresh))
            {
                error = "cursor and refresh are valid only with scope project";
                return Fail(DiagnosticsName, ref error);
            }
            if (severity is not null && !Severities.Contains(severity, StringComparer.Ordinal))
            {
                error = "severity must be error, warning or all";
                return Fail(DiagnosticsName, ref error);
            }
            var limit = DefaultLimit;
            if (value.TryGetProperty("limit", out var limitValue)
                && (limitValue.ValueKind != JsonValueKind.Number || !limitValue.TryGetInt32(out limit) || limit is < 1 or > MaximumLimit))
            {
                error = $"limit must be an integer from 1 to {MaximumLimit}";
                return Fail(DiagnosticsName, ref error);
            }
            arguments = new DiagnosticsArguments(path, severity ?? "all", limit, scope ?? FileScope, cursor, refresh);
            return true;
        }
    }

    internal static bool TryParseNavigateArguments(string json, out NavigateArguments? arguments, out string? error)
    {
        arguments = null;
        if (!TryOpen(json, NavigateName, ["action", "path", "line", "column", "new_name", "query"], out var root, out error)) return false;
        using (root)
        {
            var value = root!.RootElement;
            if (!OptionalString(value, "action", 32, out var action, out error)
                || !OptionalString(value, "path", 1024, out var path, out error)
                || !OptionalString(value, "new_name", 256, out var newName, out error)
                || !OptionalString(value, "query", 256, out var query, out error)) return Fail(NavigateName, ref error);
            if (action is null || !Actions.Contains(action, StringComparer.Ordinal))
                error = "action must be one of " + string.Join(", ", Actions);
            else if (path is null) error = "requires path";
            else if (!OptionalInteger(value, "line", out var line, out error) || !OptionalInteger(value, "column", out var column, out error)) { }
            else if (action != "symbols" && line is null) error = $"{action} requires line (1-based)";
            else if (action == "rename_preview" && newName is null) error = "rename_preview requires new_name";
            else if (action != "rename_preview" && newName is not null) error = "new_name is valid only for rename_preview";
            else if (action != "symbols" && query is not null) error = "query is valid only for symbols";
            else if (newName is not null && (newName.Trim().Length == 0 || newName.Any(char.IsControl)))
                error = "new_name must be a nonblank identifier without control characters";
            else
            {
                arguments = new NavigateArguments(action, path, line ?? 1, column ?? 1, newName, query);
                return true;
            }
            return Fail(NavigateName, ref error);
        }
    }

    private static bool TryOpen(string json, string tool, string[] fields, out JsonDocument? document, out string? error)
    {
        document = null;
        error = null;
        try
        {
            if (Encoding.UTF8.GetByteCount(json) > MaximumArgumentsBytes)
                error = $"arguments exceed {MaximumArgumentsBytes / 1024} KiB";
            else
            {
                document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
                if (document.RootElement.ValueKind != JsonValueKind.Object) error = "arguments must be a JSON object";
                else
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (!fields.Contains(property.Name, StringComparer.Ordinal))
                        { error = $"does not accept '{TextBounds.BoundDiagnostic(property.Name, 40)}'; accepted fields: {string.Join(", ", fields)}"; break; }
                        if (!seen.Add(property.Name)) { error = $"arguments repeat '{property.Name}'"; break; }
                        if (property.Value.ValueKind == JsonValueKind.String) _ = property.Value.GetString();
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            error = "arguments are not valid JSON: " + exception.Message;
        }
        catch (InvalidOperationException)
        {
            // JsonDocument decodes names and strings only when they are read, and refuses an unpaired surrogate there.
            error = "arguments must contain valid Unicode";
        }
        if (error is null) return true;
        document?.Dispose();
        document = null;
        return Fail(tool, ref error);
    }

    private static bool Fail(string tool, ref string? error)
    {
        error = $"{tool} {error}. Nothing was run.";
        return false;
    }

    private static bool OptionalString(JsonElement root, string name, int maximum, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind != JsonValueKind.String) { error = $"{name} must be a string"; return false; }
        value = element.GetString();
        if (value is null || value.Length is 0 || value.Length > maximum || !TextBounds.IsPersistable(value))
        {
            error = $"{name} must be 1–{maximum} characters of valid text";
            value = null;
            return false;
        }
        return true;
    }

    private static bool OptionalInteger(JsonElement root, string name, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var parsed) || parsed < 1)
        {
            error = $"{name} must be a positive integer (1-based)";
            return false;
        }
        value = parsed;
        return true;
    }
}

/// <summary>The currently published packs (the manager in production).</summary>
internal interface ILanguagePackSource
{
    IReadOnlyList<InstalledLanguagePack> Installed { get; }
}

/// <summary>A file's state captured before a file tool changed it, for the diagnostics delta.</summary>
internal sealed record LanguageEditBaseline(string Path, InstalledLanguagePack Pack, string? Text, bool Existed,
    ProjectLanguageSettings? Settings = null);

/// <summary>
/// Server half of the language tools: the post-edit hook (optional reported formatting, then a
/// bounded diagnostics delta), the <c>diagnostics</c> and <c>code_navigate</c> tools, and the typed
/// client of the execution container's <c>/v1/language/*</c> endpoints. Nothing here fails or blocks an edit
/// beyond its bounds: every problem becomes an explicit status in the result.
/// </summary>
/// <param name="projectSettings">A coding project's language settings by owner and project id (the projects store).</param>
internal sealed class LanguageToolService(ILanguagePackSource packs, IOwnerRuntimes owners,
    Func<Guid, Guid, CancellationToken, Task<ProjectLanguageSettings?>>? projectSettings = null)
{
    internal static readonly TimeSpan EditDiagnosticsWait = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ToolDiagnosticsWait = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan TransportGrace = TimeSpan.FromSeconds(5);
    internal const int MaximumDocumentBytes = LanguageServerEndpoints.MaximumContentBytes;
    internal const int MaximumNewItems = 25;
    internal const int MaximumResolvedItems = 10;
    internal const string FormatConfigurationPath = ".harness/format.json";
    private const int MaximumFormatConfigurationBytes = 4_096;

    internal IReadOnlyList<InstalledLanguagePack> Installed => packs.Installed;

    /// <summary>A coding worktree's project settings; null for agent roots and unset settings.</summary>
    internal async Task<ProjectLanguageSettings?> SettingsAsync(ExecRootDescriptor root, CancellationToken cancellationToken) =>
        root.ProjectId is { } project && projectSettings is not null ? await projectSettings(root.OwnerUserId, project, cancellationToken) : null;

    /// <summary>Installed packs that apply in a root: the project's selection, else all of them.</summary>
    internal IReadOnlyList<InstalledLanguagePack> Applicable(ProjectLanguageSettings? settings) =>
        settings?.Packs is { } ids ? Installed.Where(pack => ids.Contains(pack.Id, StringComparer.Ordinal)).ToArray() : Installed;

    internal InstalledLanguagePack? PackFor(string path, ProjectLanguageSettings? settings = null)
    {
        var name = Path.GetFileName(path);
        return Applicable(settings).FirstOrDefault(pack => pack.Manifest.Matches(name));
    }

    /// <summary>Reads the file a file tool is about to change when an applicable installed pack handles it.</summary>
    internal async Task<LanguageEditBaseline?> CaptureBaselineAsync(ExecRootDescriptor root, string workspace, string requestedPath,
        CancellationToken cancellationToken)
    {
        if (Installed.Count == 0) return null;
        var path = WorkspacePathNormalization.Normalize(requestedPath, workspace, out _);
        if (!LanguagePackManifest.IsSafeRelativePath(path)) return null;
        var settings = await SettingsAsync(root, cancellationToken);
        if (PackFor(path, settings) is not { } pack) return null;
        var read = LanguagePackText.ReadConfined(workspace, path, MaximumDocumentBytes);
        return new LanguageEditBaseline(path, pack, read.Text, read.Exists, settings);
    }

    /// <summary>
    /// After a successful, changing file_edit/file_create: format (when the root enables it) and
    /// append <c>format</c> and <c>diagnostics</c> objects to the tool result. Returns the content
    /// unchanged for other outcomes or files no pack handles.
    /// </summary>
    internal async Task<string> AppendAfterEditAsync(string content, LanguageEditBaseline? baseline, ExecRootDescriptor root,
        string workspace, CancellationToken cancellationToken)
    {
        if (baseline is null || JsonNode.Parse(content) is not JsonObject result) return content;
        var outcome = result["outcome"]?.GetValue<string>();
        var afterSha = result["after_sha256"]?.GetValue<string>() ?? result["sha256"]?.GetValue<string>();
        if (outcome != "success" || afterSha is null || result["path"]?.GetValue<string>() != baseline.Path) return content;
        var pack = baseline.Pack;
        var read = LanguagePackText.ReadConfined(workspace, baseline.Path, MaximumDocumentBytes);
        var text = read.Text;
        if (text is null)
        {
            result["diagnostics"] = Skipped(pack, read.Problem ?? "the edited file could not be read back");
            return result.ToJsonString(ModelInputJson.Options);
        }
        if (await FormatSettingAsync(workspace, pack, baseline.Settings, cancellationToken) is { } setting)
        {
            var (format, formatted) = setting.Error is not null
                ? (new JsonObject { ["status"] = "config_error", ["formatted"] = false, ["error"] = setting.Error }, null)
                : await FormatAsync(root, workspace, pack, baseline.Path, text, afterSha, cancellationToken);
            result["format"] = format;
            if (formatted is not null) text = formatted;
        }
        result["diagnostics"] = await DiagnosticsDeltaAsync(root, pack, baseline, text, cancellationToken);
        return result.ToJsonString(ModelInputJson.Options);
    }

    private async Task<JsonObject> DiagnosticsDeltaAsync(ExecRootDescriptor root, InstalledLanguagePack pack,
        LanguageEditBaseline baseline, string text, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaximumDocumentBytes)
            return Skipped(pack, $"the file is larger than the {MaximumDocumentBytes / 1024} KiB language-server document limit");
        // A missing baseline text (new file, or one too large/unreadable before the edit) lets the
        // execution container use an already-open document's previous analysis instead.
        var baselineText = baseline.Existed ? baseline.Text : null;
        var reply = await CallAsync<LanguageSyncReply>(root, "v1/language/sync",
            new LanguageSyncRequest(root, new LanguagePackReference(pack.Id, pack.Version), baseline.Path, text, baselineText,
                (int)EditDiagnosticsWait.TotalMilliseconds), EditDiagnosticsWait, cancellationToken);
        if (reply.Failure is { } failure) return Status(pack, LanguageStatus.Unavailable, failure);
        var sync = reply.Value!;
        if (sync.Status is not (LanguageStatus.Ok or LanguageStatus.Timeout))
            return Status(pack, sync.Status, sync.Message);
        // A delta needs both whole lists; a truncated reply reports the current problems instead.
        IReadOnlyList<LanguageDiagnostic>? before = sync.Truncated ? null
            : baseline.Existed
                ? sync.Baseline is not null && (sync.BaselineComplete || baselineText is null) ? sync.Baseline : null
                : [];
        return DiagnosticsDelta.Describe(pack.Id, sync.Status, sync.Complete, before, sync.Current, sync.CurrentTotals);
    }

    private async Task<(JsonObject Result, string? Text)> FormatAsync(ExecRootDescriptor root, string workspace,
        InstalledLanguagePack pack, string path, string text, string afterSha, CancellationToken cancellationToken)
    {
        var formatter = pack.Manifest.Formatter!;
        var stdin = formatter.Mode == LanguagePackFormatterMode.Stdin;
        if (stdin && Encoding.UTF8.GetByteCount(text) > LanguageServerEndpoints.MaximumFormatBytes)
            return (new JsonObject
            {
                ["status"] = "skipped",
                ["formatted"] = false,
                ["error"] = $"files over {LanguageServerEndpoints.MaximumFormatBytes / 1024} KiB are not formatted"
            }, null);
        if (!stdin && LanguagePackText.ReadConfined(workspace, path, MaximumDocumentBytes).Text != text)
            return (new JsonObject
            {
                ["status"] = "conflict",
                ["formatted"] = false,
                ["formatter"] = formatter.Id,
                ["error"] = "The file changed after the edit; the in-place formatter was not run."
            }, null);
        var reply = await CallAsync<LanguageFormatReply>(root, "v1/language/format",
            new LanguageFormatRequest(root, new LanguagePackReference(pack.Id, pack.Version), path,
                stdin ? Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) : null),
            TimeSpan.FromSeconds(formatter.TimeoutSeconds), cancellationToken);
        if (reply.Failure is not null || reply.Value!.Status != LanguageStatus.Ok)
            return (new JsonObject
            {
                ["status"] = reply.Value?.Status ?? LanguageStatus.Unavailable,
                ["formatted"] = false,
                ["formatter"] = formatter.Id,
                ["error"] = (reply.Failure ?? reply.Value!.Message) + " The edit itself was kept unformatted."
            }, null);
        string formatted;
        if (stdin)
        {
            try { formatted = Encoding.UTF8.GetString(Convert.FromBase64String(reply.Value.ContentBase64 ?? "")); }
            catch (FormatException)
            {
                return (new JsonObject { ["status"] = LanguageStatus.Failed, ["formatted"] = false, ["error"] = "The formatter reply was malformed; the edit was kept unformatted." }, null);
            }
            if (formatted == text)
                return (new JsonObject { ["status"] = "unchanged", ["formatted"] = false, ["formatter"] = formatter.Id }, null);
            // The confined, revision-checked whole-file replacement; a concurrent writer wins.
            var write = await FileTools.CreateAsync(new FileTools.CreateFileArguments(path, formatted, afterSha), workspace, cancellationToken);
            if (write.Outcome != "success")
                return (new JsonObject
                {
                    ["status"] = "conflict",
                    ["formatted"] = false,
                    ["formatter"] = formatter.Id,
                    ["error"] = $"The formatted text was not written ({write.Code}): {write.Error}"
                }, null);
            return (Formatted(formatter.Id, write.Sha256!, write.Diff ?? UnifiedDiff.Create(text, formatted, null)), formatted);
        }
        var formattedRead = LanguagePackText.ReadConfined(workspace, path, MaximumDocumentBytes);
        var after = formattedRead.Text;
        if (after is null)
            return (new JsonObject { ["status"] = LanguageStatus.Failed, ["formatted"] = false, ["error"] = formattedRead.Problem ?? "the formatted file could not be read" }, null);
        if (after == text)
            return (new JsonObject { ["status"] = "unchanged", ["formatted"] = false, ["formatter"] = formatter.Id }, null);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(after))).ToLowerInvariant();
        return (Formatted(formatter.Id, sha, UnifiedDiff.Create(text, after, null)), after);
    }

    private static JsonObject Formatted(string formatter, string sha256, UnifiedDiff.Result diff) => new()
    {
        ["status"] = "formatted",
        ["formatted"] = true,
        ["formatter"] = formatter,
        ["sha256"] = sha256,
        ["note"] = "The formatter rewrote the file after the edit; use this sha256 for the next expected_sha256.",
        ["diff"] = new JsonObject
        {
            ["unified"] = diff.Text,
            ["added"] = diff.Added,
            ["removed"] = diff.Removed,
            ["truncated"] = diff.Truncated
        }
    };

    internal sealed record FormatSetting(string? Error);

    /// <summary>
    /// The format decision. A coding project's explicit <c>formatOnEdit</c> setting wins (it is the
    /// owner's choice; the root file is versioned and editable by the agent); otherwise the root's
    /// <c>.harness/format.json</c>: <c>{"format_on_edit": true}</c> for every applicable pack with a
    /// formatter, or a list of pack ids. Null when formatting is off for this pack.
    /// </summary>
    private static async Task<FormatSetting?> FormatSettingAsync(string workspace, InstalledLanguagePack pack,
        ProjectLanguageSettings? settings, CancellationToken cancellationToken)
    {
        if (pack.Manifest.Formatter is null) return null;
        if (settings?.FormatOnEdit is { } projectSwitch) return projectSwitch ? new FormatSetting(null) : null;
        string json;
        try
        {
            await using var stream = WorkspaceFileSystem.OpenFileForRead(FormatConfigurationPath, workspace);
            if (stream.Length > MaximumFormatConfigurationBytes)
                return new FormatSetting($"{FormatConfigurationPath} exceeds {MaximumFormatConfigurationBytes} bytes");
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            json = LanguagePackText.StrictUtf8.GetString(bytes);
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception)) { return null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return new FormatSetting($"{FormatConfigurationPath} could not be read: {TextBounds.BoundDiagnostic(exception.Message, 200)}");
        }
        var (enabled, error) = ParseFormatSetting(json, pack.Id);
        return error ?? (enabled ? new FormatSetting(null) : null);
    }

    internal static (bool Enabled, FormatSetting? Error) ParseFormatSetting(string json, string packId)
    {
        const string expected = "must be {\"format_on_edit\": true|false|[\"pack-id\", ...]}";
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(property => property.Name != "format_on_edit")
                || root.EnumerateObject().Count() != 1)
                return (false, new FormatSetting($"{FormatConfigurationPath} {expected}"));
            var value = root.GetProperty("format_on_edit");
            return value.ValueKind switch
            {
                JsonValueKind.True => (true, null),
                JsonValueKind.False => (false, null),
                JsonValueKind.Array when value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) =>
                    (value.EnumerateArray().Any(item => item.GetString() == packId), null),
                _ => (false, new FormatSetting($"{FormatConfigurationPath} {expected}"))
            };
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) // an unpaired surrogate escape
        {
            return (false, new FormatSetting($"{FormatConfigurationPath} is not valid JSON; it {expected}"));
        }
    }

    /// <summary>The <c>diagnostics</c> tool. Returns the receipt and whether it succeeded.</summary>
    internal async Task<(string Content, bool Success)> DiagnosticsToolAsync(ExecRootDescriptor root, string workspace,
        LanguageTools.DiagnosticsArguments arguments, CancellationToken cancellationToken)
    {
        if (Installed.Count == 0) return Receipt(LanguageStatus.Unavailable, "No language pack is installed; install one in Settings → Language packs.");
        var settings = await SettingsAsync(root, cancellationToken);
        var installed = Applicable(settings);
        if (installed.Count == 0) return Receipt(LanguageStatus.Unavailable, "This project's settings select no installed language pack.");
        string? note = null;
        var path = arguments.Path is null ? null : WorkspacePathNormalization.Normalize(arguments.Path, workspace, out note);
        if (path is "." or "./") path = null;
        if (path is not null && !LanguagePackManifest.IsSafeRelativePath(path.TrimEnd('/')))
            return Receipt(LanguageStatus.Failed, "path must be a workspace-relative path without '..' segments.");
        var directory = path is null || path.EndsWith('/') || IsDirectory(workspace, path);
        path = path?.TrimEnd('/');
        var files = new List<LanguageFileDiagnostics>();
        var statuses = new List<string>();
        var messages = new List<string>();
        var analysed = 0;
        var truncated = false;
        IEnumerable<InstalledLanguagePack> targets = directory ? installed : PackFor(path!, settings) is { } match ? [match] : [];
        if (!targets.Any())
            return Receipt(LanguageStatus.Unsupported,
                $"No installed language pack handles {path}. Installed: {string.Join(", ", installed.Select(pack => $"{pack.Id} ({string.Join(" ", pack.Manifest.Files.Select(file => file.Pattern))})"))}.");
        foreach (var pack in targets)
        {
            var reply = await CallAsync<LanguageDiagnosticsReply>(root, "v1/language/diagnostics",
                new LanguageDiagnosticsRequest(root, new LanguagePackReference(pack.Id, pack.Version), path, directory,
                    (int)ToolDiagnosticsWait.TotalMilliseconds), ToolDiagnosticsWait, cancellationToken);
            if (reply.Failure is { } failure) { statuses.Add(LanguageStatus.Unavailable); messages.Add($"{pack.Id}: {failure}"); continue; }
            statuses.Add(reply.Value!.Status);
            if (reply.Value.Message is { } message) messages.Add($"{pack.Id}: {message}");
            files.AddRange(reply.Value.Files);
            analysed += reply.Value.AnalysedFiles;
            truncated |= reply.Value.Truncated;
        }
        var status = statuses.Contains(LanguageStatus.Ok) ? LanguageStatus.Ok : statuses.FirstOrDefault() ?? LanguageStatus.Unavailable;
        var result = DiagnosticsDelta.DescribeFiles(files, arguments.Severity, arguments.Limit, ref truncated);
        result["status"] = status;
        result["analysed_files"] = analysed;
        result["truncated"] = truncated;
        if (directory)
            result["coverage"] = "Files the language servers have analysed in this workspace (edited, created or queried); not a whole-project build.";
        if (messages.Count > 0) result["message"] = string.Join(" ", messages);
        if (note is not null) result["note"] = note;
        return (result.ToJsonString(ModelInputJson.Options), status == LanguageStatus.Ok || status == LanguageStatus.Timeout && files.Count > 0);
    }

    /// <summary>The <c>code_navigate</c> tool.</summary>
    internal async Task<(string Content, bool Success)> NavigateToolAsync(ExecRootDescriptor root, string workspace,
        LanguageTools.NavigateArguments arguments, CancellationToken cancellationToken)
    {
        var path = WorkspacePathNormalization.Normalize(arguments.Path, workspace, out var note);
        if (!LanguagePackManifest.IsSafeRelativePath(path))
            return Receipt(LanguageStatus.Failed, "path must be a workspace-relative file path without '..' segments.");
        if (Installed.Count == 0) return Receipt(LanguageStatus.Unavailable, "No language pack is installed; install one in Settings → Language packs.");
        var settings = await SettingsAsync(root, cancellationToken);
        if (PackFor(path, settings) is not { } pack)
            return Receipt(LanguageStatus.Unsupported,
                $"No applicable language pack handles {path}. Available here: {string.Join(", ", Applicable(settings).Select(item => item.Id))}. Use file_search for text matches.");
        var reply = await CallAsync<LanguageNavigateReply>(root, "v1/language/navigate",
            new LanguageNavigateRequest(root, new LanguagePackReference(pack.Id, pack.Version),
                arguments.Action, path, arguments.Line, arguments.Column, arguments.NewName, arguments.Query),
            TimeSpan.FromSeconds(20), cancellationToken);
        if (reply.Failure is { } failure) return Receipt(LanguageStatus.Unavailable, failure);
        if (reply.Value!.Status != LanguageStatus.Ok || reply.Value.Result is null)
            return Receipt(reply.Value.Status, reply.Value.Message ?? "The language server returned no result.");
        var result = new JsonObject { ["status"] = LanguageStatus.Ok, ["action"] = arguments.Action, ["path"] = path, ["language_pack"] = pack.Id };
        foreach (var property in reply.Value.Result.ToArray())
        {
            reply.Value.Result.Remove(property.Key);
            result[property.Key] = property.Value;
        }
        if (note is not null) result["note"] = note;
        return (result.ToJsonString(ModelInputJson.Options), true);
    }

    private static (string, bool) Receipt(string status, string message) =>
        (ModelInputJson.Serialize(new { status, error = message }), false);

    // Confined like every other workspace access: no symbolic link is followed.
    private static bool IsDirectory(string workspace, string path)
    {
        try
        {
            using var handle = WorkspaceFileSystem.OpenDirectory(workspace, path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static JsonObject Skipped(InstalledLanguagePack pack, string reason) =>
        new() { ["status"] = "skipped", ["language_pack"] = pack.Id, ["message"] = reason };

    private static JsonObject Status(InstalledLanguagePack pack, string status, string? message) =>
        new() { ["status"] = status, ["language_pack"] = pack.Id, ["message"] = message ?? status };

    private sealed record Reply<T>(T? Value, string? Failure);

    // Language work is a reason to run the owner's Pod; this call's short lease starts it when needed. The
    // transport budget starts once it is ready, so a cold start spends none of it.
    private async Task<Reply<T>> CallAsync<T>(ExecRootDescriptor root, string path, object request, TimeSpan wait, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await using var lease = await owners.AcquireAsync(root.OwnerUserId, OwnerRuntimePurpose.Language, cancellationToken);
            return new Reply<T>(await lease.Runtime.PostLanguageRuntimeAsync<T>(path, request, wait + TransportGrace, cancellationToken), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is NotSupportedException or HttpRequestException or TimeoutException
                                          or InvalidOperationException or JsonException or IOException or OperationCanceledException
                                          or OwnerRuntimeUnavailableException)
        {
            return new Reply<T>(null, "The execution runtime's language service is unavailable: " + TextBounds.BoundDiagnostic(exception.Message, 300));
        }
    }
}

/// <summary>
/// Diagnostics delta: problems are compared as a multiset keyed by (severity, source, code,
/// message), ignoring position, so a problem that only moved because lines were inserted above it
/// is neither new nor resolved. Positions in the output are those after the edit.
/// </summary>
internal static class DiagnosticsDelta
{
    internal static (IReadOnlyList<LanguageDiagnostic> New, IReadOnlyList<LanguageDiagnostic> Resolved) Compute(
        IReadOnlyList<LanguageDiagnostic> before, IReadOnlyList<LanguageDiagnostic> after)
    {
        static string Key(LanguageDiagnostic item) => $"{item.Severity}\u0001{item.Source}\u0001{item.Code}\u0001{item.Message}";
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in before) remaining[Key(item)] = remaining.GetValueOrDefault(Key(item)) + 1;
        var added = new List<LanguageDiagnostic>();
        foreach (var item in after)
        {
            var key = Key(item);
            if (remaining.TryGetValue(key, out var count) && count > 0) remaining[key] = count - 1;
            else added.Add(item);
        }
        var resolved = new List<LanguageDiagnostic>();
        // What is left of before's counts was not matched by after: resolved.
        foreach (var item in before)
        {
            var key = Key(item);
            if (remaining.TryGetValue(key, out var count) && count > 0)
            {
                resolved.Add(item);
                remaining[key] = count - 1;
            }
        }
        return (added, resolved);
    }

    internal static JsonObject Describe(string packId, string status, bool complete,
        IReadOnlyList<LanguageDiagnostic>? before, IReadOnlyList<LanguageDiagnostic> after, LanguageDiagnosticTotals? totals = null)
    {
        var result = new JsonObject { ["status"] = status, ["language_pack"] = packId, ["complete"] = complete };
        if (before is null)
        {
            result["baseline"] = "unavailable";
            result["current"] = Items(after, LanguageToolService.MaximumNewItems, out var omitted);
            if (omitted > 0) result["omitted_current"] = omitted;
        }
        else
        {
            var (added, resolved) = Compute(before, after);
            result["baseline"] = "before_edit";
            result["new"] = Items(added, LanguageToolService.MaximumNewItems, out var omittedNew);
            result["resolved"] = Items(resolved, LanguageToolService.MaximumResolvedItems, out var omittedResolved);
            if (omittedNew > 0) result["omitted_new"] = omittedNew;
            if (omittedResolved > 0) result["omitted_resolved"] = omittedResolved;
        }
        result["totals"] = Totals(totals ?? LanguageDiagnosticTotals.Of(after));
        if (!complete)
            result["message"] = "The language server had not finished analysing the edit within the wait; these are its latest results. Call diagnostics for this file to refresh.";
        return result;
    }

    internal static JsonObject DescribeFiles(IReadOnlyList<LanguageFileDiagnostics> files, string severity, int limit, ref bool truncated)
    {
        var minimum = severity switch { "error" => 0, "warning" => 1, _ => 3 };
        var entries = new JsonArray();
        var all = new List<LanguageDiagnostic>();
        var budget = limit;
        foreach (var file in files.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            all.AddRange(file.Diagnostics);
            var selected = file.Diagnostics.Where(item => LanguageSession.SeverityRank(item.Severity) <= minimum).ToArray();
            if (selected.Length == 0) continue;
            var items = Items(selected, Math.Max(0, budget), out var omitted);
            budget -= items.Count;
            truncated |= omitted > 0;
            entries.Add(new JsonObject
            {
                ["path"] = file.Path,
                ["totals"] = Totals(LanguageDiagnosticTotals.Of(file.Diagnostics)),
                ["complete"] = file.Complete,
                ["problems"] = items
            });
        }
        return new JsonObject { ["files"] = entries, ["totals"] = Totals(LanguageDiagnosticTotals.Of(all)) };
    }

    private static JsonArray Items(IReadOnlyList<LanguageDiagnostic> items, int limit, out int omitted)
    {
        var ordered = items.OrderBy(item => LanguageSession.SeverityRank(item.Severity)).ThenBy(item => item.Line).ThenBy(item => item.Column);
        var array = new JsonArray();
        foreach (var item in ordered.Take(limit))
        {
            var entry = new JsonObject
            {
                ["severity"] = item.Severity,
                ["line"] = item.Line,
                ["column"] = item.Column,
                ["message"] = item.Message
            };
            if (item.Source is not null) entry["source"] = item.Source;
            if (item.Code is not null) entry["code"] = item.Code;
            array.Add(entry);
        }
        omitted = Math.Max(0, items.Count - array.Count);
        return array;
    }

    private static JsonObject Totals(LanguageDiagnosticTotals totals) => new()
    {
        ["error"] = totals.Error,
        ["warning"] = totals.Warning,
        ["information"] = totals.Information,
        ["hint"] = totals.Hint
    };
}
