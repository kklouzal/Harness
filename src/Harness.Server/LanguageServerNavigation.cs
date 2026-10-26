using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// <c>code_navigate</c> requests against a session's language server. Positions in and out are
/// 1-based lines and Unicode-scalar columns; result paths are root-relative (or absolute with
/// <c>outside_root: true</c>); every list is bounded. <c>rename_preview</c> applies the server's
/// workspace edit to in-memory copies and returns per-file diffs: nothing is written.
/// </summary>
internal sealed class LanguageNavigator(LanguageSession session, LanguageServerInstance server, LanguageRoot root,
    DateTimeOffset deadline, LanguageRuntimeOptions options)
{
    internal const int MaximumLocations = 100;
    internal const int MaximumSymbols = 200;
    internal const int MaximumHoverCharacters = 4_000;
    internal const int MaximumRenameFiles = 50;
    internal const int MaximumRenameDiffBytes = 32_768;
    private const int PreviewCharacters = 200;
    private readonly Dictionary<string, string?> _texts = new(StringComparer.Ordinal);

    internal async Task<JsonObject> RunAsync(LanguageNavigation request, string text, CancellationToken cancellationToken)
    {
        var uri = LanguageUri.FromPath(Path.Combine(root.Directory, request.Path));
        _texts[LanguageUri.Key(uri)] = text;
        var lines = LanguagePositions.Lines(text);
        if (request.Action != "symbols" && (request.Line < 1 || request.Line > lines.Length))
            throw new LanguageOperationException(LanguageStatus.Failed,
                $"line {request.Line} is outside {request.Path}, which has {lines.Length} line(s).");
        var position = request.Action == "symbols" ? null : new JsonObject
        {
            ["line"] = request.Line - 1,
            ["character"] = LanguagePositions.FromColumn(lines[request.Line - 1], request.Column, server.PositionEncoding)
        };
        var document = new JsonObject { ["uri"] = uri };
        return request.Action switch
        {
            "definition" => await LocationsAsync("definitionProvider", "textDocument/definition",
                new JsonObject { ["textDocument"] = document, ["position"] = position }, cancellationToken),
            "references" => await LocationsAsync("referencesProvider", "textDocument/references",
                new JsonObject
                {
                    ["textDocument"] = document,
                    ["position"] = position,
                    ["context"] = new JsonObject { ["includeDeclaration"] = true }
                }, cancellationToken),
            "hover" => await HoverAsync(document, position!, cancellationToken),
            "symbols" when request.Query is not null => await WorkspaceSymbolsAsync(request.Query, cancellationToken),
            "symbols" => await DocumentSymbolsAsync(document, uri, cancellationToken),
            "rename_preview" => await RenameAsync(document, position!, request.NewName!, cancellationToken),
            _ => throw new LanguageOperationException(LanguageStatus.Unsupported, $"Unknown navigation action {request.Action}.")
        };
    }

    private void Require(string capability, string action)
    {
        if (!server.Capabilities.TryGetProperty(capability, out var value) || value.ValueKind is JsonValueKind.False or JsonValueKind.Null)
            throw new LanguageOperationException(LanguageStatus.Unsupported,
                $"The {server.Spec.Id} language server does not support {action}.");
    }

    private Task<JsonElement> RequestAsync(string method, JsonNode parameters, CancellationToken cancellationToken)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new LanguageOperationException(LanguageStatus.Timeout, "The navigation deadline passed.");
        return RequestCoreAsync(method, parameters, remaining, cancellationToken);
    }

    private async Task<JsonElement> RequestCoreAsync(string method, JsonNode parameters, TimeSpan remaining, CancellationToken cancellationToken)
    {
        try { return await server.Connection.RequestAsync(method, parameters, remaining, cancellationToken); }
        catch (TimeoutException exception) { throw new LanguageOperationException(LanguageStatus.Timeout, exception.Message); }
        catch (LspResponseException exception) { throw new LanguageOperationException(LanguageStatus.Failed, exception.Message); }
        catch (LspProtocolException exception) { throw new LanguageOperationException(LanguageStatus.Unavailable, exception.Message); }
    }

    private async Task<JsonObject> LocationsAsync(string capability, string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        Require(capability, method["textDocument/".Length..]);
        var result = await RequestAsync(method, parameters, cancellationToken);
        var items = result.ValueKind switch
        {
            JsonValueKind.Array => result.EnumerateArray().ToArray(),
            JsonValueKind.Object => [result],
            _ => []
        };
        var locations = new JsonArray();
        foreach (var item in items)
        {
            if (locations.Count >= MaximumLocations) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var targetUri = item.TryGetProperty("targetUri", out var link) ? link : item.TryGetProperty("uri", out var plain) ? plain : default;
            var range = item.TryGetProperty("targetSelectionRange", out var selection) ? selection
                : item.TryGetProperty("range", out var plainRange) ? plainRange : default;
            if (targetUri.ValueKind != JsonValueKind.String) continue;
            if (Location(targetUri.GetString()!, range) is { } location) locations.Add(location);
        }
        return new JsonObject
        {
            ["locations"] = locations,
            ["total"] = items.Length,
            ["truncated"] = items.Length > locations.Count
        };
    }

    private async Task<JsonObject> HoverAsync(JsonObject document, JsonObject position, CancellationToken cancellationToken)
    {
        Require("hoverProvider", "hover");
        var result = await RequestAsync("textDocument/hover", new JsonObject { ["textDocument"] = document, ["position"] = position },
            cancellationToken);
        var text = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("contents", out var contents)
            ? HoverText(contents).Trim() : "";
        var clipped = text.Length > MaximumHoverCharacters;
        return new JsonObject
        {
            ["contents"] = clipped ? TextBounds.Truncate(text, MaximumHoverCharacters) + "…" : text,
            ["truncated"] = clipped
        };
    }

    private static string HoverText(JsonElement contents) => contents.ValueKind switch
    {
        JsonValueKind.String => contents.GetString()!,
        JsonValueKind.Array => string.Join("\n\n", contents.EnumerateArray().Select(HoverText)),
        JsonValueKind.Object when contents.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String =>
            contents.TryGetProperty("language", out var language) && language.ValueKind == JsonValueKind.String
                ? $"```{language.GetString()}\n{value.GetString()}\n```" : value.GetString()!,
        _ => ""
    };

    private async Task<JsonObject> DocumentSymbolsAsync(JsonObject document, string uri, CancellationToken cancellationToken)
    {
        Require("documentSymbolProvider", "document symbols");
        var result = await RequestAsync("textDocument/documentSymbol", new JsonObject { ["textDocument"] = document }, cancellationToken);
        var symbols = new JsonArray();
        var total = 0;
        if (result.ValueKind == JsonValueKind.Array)
            foreach (var item in result.EnumerateArray()) AddSymbol(item, uri, null, 0, symbols, ref total);
        return new JsonObject { ["symbols"] = symbols, ["total"] = total, ["truncated"] = total > symbols.Count };
    }

    private void AddSymbol(JsonElement item, string uri, string? container, int depth, JsonArray symbols, ref int total)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            return;
        total++;
        var hasLocation = item.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.Object;
        var symbolUri = hasLocation && location.TryGetProperty("uri", out var locationUri)
            && locationUri.ValueKind == JsonValueKind.String ? locationUri.GetString()! : uri;
        var range = item.TryGetProperty("selectionRange", out var selection) ? selection
            : hasLocation && location.TryGetProperty("range", out var nestedRange) ? nestedRange
            : item.TryGetProperty("range", out var plain) ? plain : default;
        if (symbols.Count < MaximumSymbols && Location(symbolUri, range) is { } entry)
        {
            entry.Remove("text");
            var symbol = new JsonObject
            {
                ["name"] = TextBounds.BoundDiagnostic(name.GetString()!, 200),
                ["kind"] = SymbolKind(item),
                ["depth"] = depth
            };
            var containerName = item.TryGetProperty("containerName", out var declared) && declared.ValueKind == JsonValueKind.String
                ? declared.GetString() : container;
            if (!string.IsNullOrEmpty(containerName)) symbol["container"] = TextBounds.BoundDiagnostic(containerName, 200);
            foreach (var property in entry.ToArray())
            {
                entry.Remove(property.Key);
                symbol[property.Key] = property.Value;
            }
            symbols.Add(symbol);
        }
        if (item.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array && depth < 16)
            foreach (var child in children.EnumerateArray()) AddSymbol(child, uri, name.GetString(), depth + 1, symbols, ref total);
    }

    private static readonly string[] SymbolKinds =
    [
        "file", "module", "namespace", "package", "class", "method", "property", "field", "constructor", "enum",
        "interface", "function", "variable", "constant", "string", "number", "boolean", "array", "object", "key",
        "null", "enum_member", "struct", "event", "operator", "type_parameter"
    ];

    private static string SymbolKind(JsonElement item) =>
        item.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out var value) && value >= 1 && value <= SymbolKinds.Length
            ? SymbolKinds[value - 1] : "unknown";

    private async Task<JsonObject> WorkspaceSymbolsAsync(string query, CancellationToken cancellationToken)
    {
        Require("workspaceSymbolProvider", "workspace symbol search");
        var result = await RequestAsync("workspace/symbol", new JsonObject { ["query"] = query }, cancellationToken);
        var symbols = new JsonArray();
        var total = 0;
        if (result.ValueKind == JsonValueKind.Array)
            foreach (var item in result.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("location", out var location)
                    && location.ValueKind == JsonValueKind.Object && location.TryGetProperty("uri", out var uri)
                    && uri.ValueKind == JsonValueKind.String)
                    AddSymbol(item, uri.GetString()!, null, 0, symbols, ref total);
            }
        return new JsonObject { ["symbols"] = symbols, ["total"] = total, ["truncated"] = total > symbols.Count };
    }

    private async Task<JsonObject> RenameAsync(JsonObject document, JsonObject position, string newName, CancellationToken cancellationToken)
    {
        Require("renameProvider", "rename");
        if (server.Capabilities.TryGetProperty("renameProvider", out var provider) && provider.ValueKind == JsonValueKind.Object
            && provider.TryGetProperty("prepareProvider", out var prepare) && prepare.ValueKind == JsonValueKind.True)
        {
            var prepared = await RequestAsync("textDocument/prepareRename",
                new JsonObject { ["textDocument"] = document.DeepClone(), ["position"] = position.DeepClone() }, cancellationToken);
            if (prepared.ValueKind == JsonValueKind.Null)
                throw new LanguageOperationException(LanguageStatus.Failed,
                    "The language server reports that the symbol at this position cannot be renamed.");
        }
        var edit = await RequestAsync("textDocument/rename",
            new JsonObject { ["textDocument"] = document, ["position"] = position.DeepClone(), ["newName"] = newName }, cancellationToken);
        var files = new SortedDictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        var unsupported = new JsonArray();
        if (edit.ValueKind == JsonValueKind.Object && edit.TryGetProperty("documentChanges", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in changes.EnumerateArray())
            {
                if (change.ValueKind != JsonValueKind.Object) continue;
                if (change.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String)
                {
                    var target = change.TryGetProperty("uri", out var oldUri) && oldUri.ValueKind == JsonValueKind.String ? oldUri.GetString()
                        : change.TryGetProperty("newUri", out var renamed) && renamed.ValueKind == JsonValueKind.String ? renamed.GetString() : null;
                    unsupported.Add($"{kind.GetString()} {Display(target)}");
                    continue;
                }
                if (change.TryGetProperty("textDocument", out var textDocument) && textDocument.ValueKind == JsonValueKind.Object
                    && textDocument.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String
                    && change.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
                    Add(files, uri.GetString()!, edits);
            }
        }
        else if (edit.ValueKind == JsonValueKind.Object && edit.TryGetProperty("changes", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in map.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Array) Add(files, property.Name, property.Value);
        }
        var previews = new JsonArray();
        var budget = MaximumRenameDiffBytes;
        var totalEdits = 0;
        foreach (var (uri, edits) in files)
        {
            totalEdits += edits.Count;
            if (previews.Count >= MaximumRenameFiles) continue;
            var path = LanguageUri.ToRelative(uri, root.Directory);
            var entry = new JsonObject { ["path"] = path ?? Display(uri), ["edits"] = edits.Count };
            if (path is null) { entry["outside_root"] = true; entry["error"] = "outside the execution root; not previewed"; previews.Add(entry); continue; }
            var text = Text(uri);
            if (text is null) { entry["error"] = "the file could not be read for the preview"; previews.Add(entry); continue; }
            if (!TryApply(text, edits, out var updated))
            {
                entry["error"] = "the server's edits overlap or fall outside the file; not previewed";
                previews.Add(entry);
                continue;
            }
            var diff = UnifiedDiff.Create(text, updated, null);
            var bytes = System.Text.Encoding.UTF8.GetByteCount(diff.Text);
            entry["added"] = diff.Added;
            entry["removed"] = diff.Removed;
            if (bytes <= budget)
            {
                entry["diff"] = diff.Text;
                entry["truncated"] = diff.Truncated;
                budget -= bytes;
            }
            else entry["diff_omitted"] = "the preview byte budget is exhausted";
            previews.Add(entry);
        }
        var result = new JsonObject
        {
            ["applied"] = false,
            ["note"] = "Preview only: no file was changed. Apply the edits with file_edit (one call per file, edits[] for several spans).",
            ["files"] = previews,
            ["total_files"] = files.Count,
            ["total_edits"] = totalEdits
        };
        if (unsupported.Count > 0) result["unsupported_operations"] = unsupported;
        return result;
    }

    private static void Add(SortedDictionary<string, List<JsonElement>> files, string uri, JsonElement edits)
    {
        if (!files.TryGetValue(uri, out var list)) files[uri] = list = [];
        list.AddRange(edits.EnumerateArray().Select(item => item.Clone()));
    }

    private bool TryApply(string text, List<JsonElement> edits, out string updated)
    {
        updated = text;
        var lines = LanguagePositions.Lines(text);
        var lineStarts = new int[lines.Length];
        for (int index = 1, offset = 0; index < lines.Length; index++) lineStarts[index] = offset += lines[index - 1].Length + 1;
        var spans = new List<(int Start, int End, string Text)>();
        foreach (var edit in edits)
        {
            if (edit.ValueKind != JsonValueKind.Object
                || !edit.TryGetProperty("range", out var range) || !edit.TryGetProperty("newText", out var newText)
                || newText.ValueKind != JsonValueKind.String
                || !LanguageDiagnosticConverter.TryPosition(range, "start", out var startLine, out var startCharacter)
                || !LanguageDiagnosticConverter.TryPosition(range, "end", out var endLine, out var endCharacter)
                || startLine >= lines.Length || endLine >= lines.Length)
                return false;
            var start = Offset(lines, lineStarts, startLine, startCharacter);
            var end = Offset(lines, lineStarts, endLine, endCharacter);
            if (end < start) return false;
            spans.Add((start, end, newText.GetString()!));
        }
        // Stable: insertions at one position keep the server's array order (LSP TextEdit[] semantics).
        spans = spans.OrderBy(span => span.Start).ToList();
        for (var index = 1; index < spans.Count; index++)
            if (spans[index].Start < spans[index - 1].End) return false;
        var builder = new System.Text.StringBuilder(text.Length);
        var cursor = 0;
        foreach (var (start, end, replacement) in spans)
        {
            builder.Append(text, cursor, start - cursor).Append(replacement);
            cursor = end;
        }
        builder.Append(text, cursor, text.Length - cursor);
        updated = builder.ToString();
        return true;
    }

    // UTF-16 string offset of an LSP position in the server's encoding, clamped to the line.
    private int Offset(string[] lines, int[] lineStarts, int line, int character)
    {
        var column = LanguagePositions.ToColumn(lines[line], character, server.PositionEncoding);
        var offset = 0;
        var scalars = 0;
        var content = lines[line].TrimEnd('\r');
        foreach (var rune in content.EnumerateRunes())
        {
            if (scalars >= column - 1) break;
            offset += rune.Utf16SequenceLength;
            scalars++;
        }
        return lineStarts[line] + offset;
    }

    private JsonObject? Location(string uri, JsonElement range)
    {
        if (!LanguageDiagnosticConverter.TryPosition(range, "start", out var startLine, out var startCharacter)) return null;
        LanguageDiagnosticConverter.TryPosition(range, "end", out var endLine, out var endCharacter);
        var path = LanguageUri.ToRelative(uri, root.Directory);
        var lines = Text(uri) is { } text ? LanguagePositions.Lines(text) : null;
        string? Line(int number) => lines is not null && number < lines.Length ? lines[number] : null;
        var location = new JsonObject
        {
            ["path"] = path ?? Display(uri),
            ["line"] = startLine + 1,
            ["column"] = LanguagePositions.ToColumn(Line(startLine), startCharacter, server.PositionEncoding),
            ["end_line"] = Math.Max(startLine, endLine) + 1,
            ["end_column"] = LanguagePositions.ToColumn(Line(endLine), endCharacter, server.PositionEncoding)
        };
        if (path is null) location["outside_root"] = true;
        if (Line(startLine) is { } preview)
        {
            var trimmed = preview.TrimEnd('\r').Trim();
            location["text"] = trimmed.Length > PreviewCharacters ? TextBounds.Truncate(trimmed, PreviewCharacters) + "…" : trimmed;
        }
        return location;
    }

    // Text for previews and position conversion: the open document, else a confined bounded read
    // of a file under the root. Files outside the root are not read (positions stay approximate).
    private string? Text(string uri)
    {
        var key = LanguageUri.Key(uri);
        if (_texts.TryGetValue(key, out var cached)) return cached;
        var text = session.DocumentText(key);
        if (text is null && LanguageUri.ToRelative(key, root.Directory) is { } relative && _texts.Count < 64)
            text = LanguagePackText.ReadConfined(root.Directory, relative, options.MaximumDocumentBytes).Text;
        _texts[key] = text;
        return text;
    }

    private static string Display(string? uri) => uri is null ? "" : LanguageUri.ToPath(uri) is { } path
        ? TextBounds.BoundDiagnostic(path, 1024) : TextBounds.BoundDiagnostic(uri, 1024);
}
