using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class FileTools
{
    internal const string ReadName = "file_read";
    internal const string EditName = "file_edit";
    internal const string CreateName = "file_create";
    internal const string ListName = "file_list";
    internal const string SearchName = "file_search";
    internal const int MaxPathLength = 4_096;
    internal const int MaxGlobLength = 512;
    internal const int MaxSearchQueryLength = 1_024;
    internal const int DefaultListLimit = 100;
    internal const int MaxListLimit = 200;
    internal const int DefaultSearchLimit = 50;
    internal const int MaxSearchLimit = 100;
    internal const int MaxVisitedEntries = 100_000;
    internal const int MaxSearchFiles = 10_000;
    internal const int MaxSearchFileBytes = 4 * 1_024 * 1_024;
    internal const int MaxSearchAggregateBytes = 32 * 1_024 * 1_024;
    internal const int MaxSearchLineCharacters = 1_000;
    internal const int MaxEditTextLength = 30_000;
    internal const int MaxCreateContentLength = 30_000;
    internal const int MaxReadContentBytes = 131_072;
    internal const int MaxMutationFileBytes = 16 * 1_024 * 1_024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly ConcurrentDictionary<string, PathLock> PathLocks =
        new(StringComparer.Ordinal);

    internal static int PathLockCount => PathLocks.Count;

    internal static readonly HarnessToolDefinition ListToolDefinition = new(
        ListName,
        "Find workspace paths; bounded sorted list, * or ? glob. Set include_hidden for dotfiles; no symlinks. " +
        "Truncated/skipped is incomplete.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                path = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxPathLength,
                    @default = "."
                },
                glob = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxGlobLength
                },
                recursive = new
                {
                    type = "boolean",
                    @default = false
                },
                include_hidden = new
                {
                    type = "boolean",
                    @default = false
                },
                limit = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaxListLimit,
                    @default = DefaultListLimit
                }
            },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition SearchToolDefinition = new(
        SearchName,
        "Find workspace text/code lines: literal/case-sensitive default, .NET nonbacktracking regex (not rg), * or " +
        "? glob. Hidden needs include_hidden unless explicit; no symlinks. Bounded, not proof of absence.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                query = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxSearchQueryLength
                },
                path = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxPathLength,
                    @default = "."
                },
                glob = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxGlobLength
                },
                regex = new
                {
                    type = "boolean",
                    @default = false
                },
                case_sensitive = new
                {
                    type = "boolean",
                    @default = true
                },
                include_hidden = new
                {
                    type = "boolean",
                    @default = false
                },
                limit = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaxSearchLimit,
                    @default = DefaultSearchLimit
                }
            },
            required = new[] { "query" },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition ReadToolDefinition = new(
        ReadName,
        "Inspect UTF-8 text or hex/base64 bytes before edits. Lines 1-based; binary byte offsets only. Returns " +
        "whole-file SHA-256; continue with start_byte=next_byte.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                path = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxPathLength
                },
                encoding = new
                {
                    type = "string",
                    @enum = new[] { "utf8", "hex", "base64" },
                    @default = "utf8"
                },
                start_line = new
                {
                    type = "integer",
                    minimum = 1
                },
                end_line = new
                {
                    type = "integer",
                    minimum = 1
                },
                start_byte = new
                {
                    type = "integer",
                    minimum = 0,
                    description = "Excludes start_line/end_line."
                }
            },
            required = new[] { "path" },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition EditToolDefinition = new(
        EditName,
        $"Change UTF-8 via unique exact old_text; copy expected_sha256 from file_read. Max {MaxMutationFileBytes} " +
        $"file bytes. Stale hash allowed unless require_sha256_match=true.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                path = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxPathLength
                },
                old_text = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxEditTextLength
                },
                new_text = new
                {
                    type = "string",
                    maxLength = MaxEditTextLength
                },
                expected_sha256 = new
                {
                    type = "string",
                    minLength = 64,
                    maxLength = 64,
                    pattern = "^[0-9a-f]{64}$"
                },
                require_sha256_match = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Fail when expected_sha256 is stale."
                }
            },
            required = new[] { "path", "old_text", "new_text", "expected_sha256" },
            additionalProperties = false
        }));

    internal static readonly HarnessToolDefinition CreateToolDefinition = new(
        CreateName,
        $"Atomically create/replace UTF-8 (30,000 chars; max {MaxMutationFileBytes} file bytes). Replacement needs " +
        $"file_read expected_sha256; file_edit for local changes.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                path = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxPathLength
                },
                content = new
                {
                    type = "string",
                    maxLength = MaxCreateContentLength
                },
                expected_sha256 = new
                {
                    type = "string",
                    minLength = 64,
                    maxLength = 64,
                    pattern = "^[0-9a-f]{64}$"
                }
            },
            required = new[] { "path", "content" },
            additionalProperties = false
        }));

    internal static bool TryParseReadArguments(
        string json,
        out ReadFileArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, ReadName, out var document, out error)) return false;
        using (document)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "path", "start_line", "end_line", "start_byte", "encoding" };
            if (!ValidateProperties(document.RootElement, ReadName, allowed, out error)) return false;
            if (!TryRequiredString(document.RootElement, ReadName, "path", MaxPathLength, allowEmpty: false,
                    out var path, out error)) return false;
            if (!TryOptionalString(document.RootElement, ReadName, "encoding", 6, "utf8", out var encoding, out error))
                return false;
            if (encoding is not ("utf8" or "hex" or "base64"))
            {
                error = "file_read argument 'encoding' must be utf8, hex, or base64.";
                return false;
            }
            if (encoding != "utf8" && (document.RootElement.TryGetProperty("start_line", out _)
                                        || document.RootElement.TryGetProperty("end_line", out _)))
            {
                error = "file_read binary encodings cannot be combined with line selectors; use start_byte.";
                return false;
            }

            int? startByte = null;
            if (document.RootElement.TryGetProperty("start_byte", out var startByteValue))
            {
                if (startByteValue.ValueKind != JsonValueKind.Number
                    || !startByteValue.TryGetInt32(out var parsedStartByte)
                    || parsedStartByte < 0)
                {
                    error = "file_read argument 'start_byte' must be a nonnegative integer.";
                    return false;
                }
                if (document.RootElement.TryGetProperty("start_line", out _)
                    || document.RootElement.TryGetProperty("end_line", out _))
                {
                    error = "file_read argument 'start_byte' cannot be combined with 'start_line' or 'end_line'.";
                    return false;
                }
                startByte = parsedStartByte;
            }

            var startLine = 1;
            if (!TryOptionalPositiveInt(document.RootElement, ReadName, "start_line", ref startLine, out error))
                return false;
            int? endLine = null;
            if (document.RootElement.TryGetProperty("end_line", out var endValue))
            {
                if (endValue.ValueKind != JsonValueKind.Number
                    || !endValue.TryGetInt32(out var parsedEnd)
                    || parsedEnd < 1)
                {
                    error = "file_read argument 'end_line' must be a positive integer.";
                    return false;
                }
                endLine = parsedEnd;
            }
            if (endLine < startLine)
            {
                error = "file_read argument 'end_line' must be greater than or equal to 'start_line'.";
                return false;
            }

            arguments = new ReadFileArguments(path!, startLine, endLine, startByte, encoding);
            return true;
        }
    }

    internal static bool TryParseEditArguments(
        string json,
        out EditFileArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, EditName, out var document, out error)) return false;
        using (document)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "path", "old_text", "new_text", "expected_sha256", "require_sha256_match" };
            if (!ValidateProperties(document.RootElement, EditName, allowed, out error)) return false;
            if (!TryRequiredString(document.RootElement, EditName, "path", MaxPathLength, allowEmpty: false,
                    out var path, out error)
                || !TryRequiredString(document.RootElement, EditName, "old_text", MaxEditTextLength,
                    allowEmpty: false, out var oldText, out error)
                || !TryRequiredString(document.RootElement, EditName, "new_text", MaxEditTextLength,
                    allowEmpty: true, out var newText, out error)
                || !TryRequiredString(document.RootElement, EditName, "expected_sha256", 64,
                    allowEmpty: false, out var expectedHash, out error))
                return false;

            if (expectedHash!.Length != 64 || expectedHash.Any(character =>
                    character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            {
                error = "file_edit argument 'expected_sha256' must be exactly 64 lowercase hexadecimal characters.";
                return false;
            }

            if (!TryOptionalBool(
                    document.RootElement, EditName, "require_sha256_match", false,
                    out var requireSha256Match, out error))
                return false;

            arguments = new EditFileArguments(
                path!, oldText!, newText!, expectedHash, requireSha256Match);
            return true;
        }
    }

    internal static bool TryParseCreateArguments(
        string json,
        out CreateFileArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, CreateName, out var document, out error)) return false;
        using (document)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "path", "content", "expected_sha256" };
            if (!ValidateProperties(document.RootElement, CreateName, allowed, out error)) return false;
            if (!TryRequiredString(document.RootElement, CreateName, "path", MaxPathLength,
                    allowEmpty: false, out var path, out error)
                || !TryRequiredString(document.RootElement, CreateName, "content", MaxCreateContentLength,
                    allowEmpty: true, out var content, out error))
                return false;

            string? expectedHash = null;
            if (document.RootElement.TryGetProperty("expected_sha256", out var expectedValue))
            {
                if (expectedValue.ValueKind != JsonValueKind.String)
                {
                    error = "file_create argument 'expected_sha256' must be a string.";
                    return false;
                }
                expectedHash = expectedValue.GetString();
                if (!IsLowerSha256(expectedHash))
                {
                    error = "file_create argument 'expected_sha256' must be exactly 64 lowercase hexadecimal characters.";
                    return false;
                }
            }

            arguments = new CreateFileArguments(path!, content!, expectedHash);
            return true;
        }
    }

    internal static bool TryParseListArguments(
        string json,
        out ListFileArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, ListName, out var document, out error)) return false;
        using (document)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "path", "glob", "recursive", "include_hidden", "limit" };
            if (!ValidateProperties(document.RootElement, ListName, allowed, out error)
                || !TryOptionalString(
                    document.RootElement, ListName, "path", MaxPathLength, ".", out var path, out error)
                || !TryOptionalString(
                    document.RootElement, ListName, "glob", MaxGlobLength, null, out var glob, out error)
                || !TryOptionalBool(
                    document.RootElement, ListName, "recursive", false, out var recursive, out error)
                || !TryOptionalBool(
                    document.RootElement, ListName, "include_hidden", false, out var includeHidden, out error)
                || !TryOptionalBoundedInt(
                    document.RootElement, ListName, "limit", 1, MaxListLimit,
                    DefaultListLimit, out var limit, out error))
                return false;

            arguments = new ListFileArguments(path!, glob, recursive, includeHidden, limit);
            return true;
        }
    }

    internal static bool TryParseSearchArguments(
        string json,
        out SearchFileArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, SearchName, out var document, out error)) return false;
        using (document)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "query", "path", "glob", "regex", "case_sensitive", "include_hidden", "limit" };
            if (!ValidateProperties(document.RootElement, SearchName, allowed, out error)
                || !TryRequiredString(
                    document.RootElement, SearchName, "query", MaxSearchQueryLength,
                    allowEmpty: false, out var query, out error)
                || !TryOptionalString(
                    document.RootElement, SearchName, "path", MaxPathLength, ".", out var path, out error)
                || !TryOptionalString(
                    document.RootElement, SearchName, "glob", MaxGlobLength, null, out var glob, out error)
                || !TryOptionalBool(
                    document.RootElement, SearchName, "regex", false, out var regex, out error)
                || !TryOptionalBool(
                    document.RootElement, SearchName, "case_sensitive", true,
                    out var caseSensitive, out error)
                || !TryOptionalBool(
                    document.RootElement, SearchName, "include_hidden", false,
                    out var includeHidden, out error)
                || !TryOptionalBoundedInt(
                    document.RootElement, SearchName, "limit", 1, MaxSearchLimit,
                    DefaultSearchLimit, out var limit, out error))
                return false;
            if (query!.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                error = "file_search argument 'query' must be one line and cannot contain NUL.";
                return false;
            }

            arguments = new SearchFileArguments(
                query, path!, glob, regex, caseSensitive, includeHidden, limit);
            return true;
        }
    }

    internal static ListFileResult List(
        ListFileArguments arguments,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveDiscoveryPath(
                arguments.Path, workspace, requireDirectory: true,
                out var fullPath, out var code, out var message))
            return ListError(arguments, code!, message!);

        try
        {
            var state = new WorkspaceScanState();
            var entries = new List<ListFileEntry>(arguments.Limit);
            var truncated = false;
            foreach (var entry in EnumerateWorkspaceEntries(
                         fullPath!, workspace, arguments.Recursive,
                         arguments.IncludeHidden, state, cancellationToken))
            {
                if (!MatchesGlob(arguments.Glob, entry.MatchRelativePath)) continue;
                if (entries.Count == arguments.Limit)
                {
                    truncated = true;
                    break;
                }
                entries.Add(new ListFileEntry(entry.WorkspaceRelativePath, entry.Type));
            }
            truncated |= state.LimitReached;
            return new ListFileResult(
                "success", truncated ? "truncated" : "ok", arguments.Path,
                entries, truncated, arguments.Limit, state.VisitedEntries,
                state.SkippedEntries, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ListError(arguments, "list_failed", Bound(exception.Message));
        }
    }

    internal static async Task<SearchFileResult> SearchAsync(
        SearchFileArguments arguments,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveDiscoveryPath(
                arguments.Path, workspace, requireDirectory: false,
                out var fullPath, out var code, out var message))
            return SearchError(arguments, code!, message!);

        Regex? expression = null;
        if (arguments.Regex)
        {
            try
            {
                var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
                if (!arguments.CaseSensitive) options |= RegexOptions.IgnoreCase;
                expression = new Regex(
                    arguments.Query, options, TimeSpan.FromMilliseconds(100));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                return SearchError(arguments, "invalid_regex", Bound(exception.Message));
            }
        }

        try
        {
            var state = new WorkspaceScanState();
            var matches = new List<SearchFileMatch>(arguments.Limit);
            long scannedBytes = 0;
            var scannedFiles = 0;
            var skippedFiles = 0;
            var truncated = false;
            var recursive = Directory.Exists(fullPath);
            foreach (var entry in EnumerateWorkspaceEntries(
                         fullPath!, workspace, recursive,
                         arguments.IncludeHidden, state, cancellationToken,
                         includeRootFile: true,
                         breadthFirst: true))
            {
                if (entry.Type != "file" || !MatchesGlob(arguments.Glob, entry.MatchRelativePath))
                    continue;
                if (scannedFiles == MaxSearchFiles)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    await using var stream = OpenWorkspaceFileForRead(
                        entry.WorkspaceRelativePath, workspace);
                    var length = stream.Length;
                    if (length > MaxSearchFileBytes)
                    {
                        skippedFiles++;
                        continue;
                    }
                    if (scannedBytes + length > MaxSearchAggregateBytes)
                    {
                        truncated = true;
                        break;
                    }
                    scannedFiles++;
                    string text;
                    var startPosition = stream.Position;
                    try
                    {
                        // File length is only an early admission hint: another
                        // process can append after it is sampled. Bound the read
                        // itself by both remaining scan work and per-file policy.
                        var remainingBytes = checked((int)(MaxSearchAggregateBytes - scannedBytes));
                        text = await ReadSearchTextAsync(stream,
                            Math.Min(MaxSearchFileBytes, remainingBytes), cancellationToken);
                    }
                    finally
                    {
                        // Invalid UTF-8 and interrupted reads still consume the scan budget.
                        scannedBytes += stream.Position - startPosition;
                    }
                    if (scannedBytes > MaxSearchAggregateBytes)
                    {
                        truncated = true;
                        break;
                    }
                    using var reader = new StringReader(text);
                    var lineNumber = 0;
                    while (reader.ReadLine() is { } line)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        lineNumber++;
                        int matchIndex;
                        if (expression is null)
                        {
                            matchIndex = line.IndexOf(
                                arguments.Query,
                                arguments.CaseSensitive
                                    ? StringComparison.Ordinal
                                    : StringComparison.OrdinalIgnoreCase);
                        }
                        else
                        {
                            var match = expression.Match(line);
                            matchIndex = match.Success ? match.Index : -1;
                        }
                        if (matchIndex < 0) continue;
                        if (matches.Count == arguments.Limit)
                        {
                            truncated = true;
                            break;
                        }
                        matches.Add(new SearchFileMatch(
                            entry.WorkspaceRelativePath, lineNumber,
                            SearchLine(line, matchIndex)));
                    }
                    if (truncated) break;
                }
                catch (DecoderFallbackException)
                {
                    skippedFiles++;
                }
                catch (FileSizeLimitException)
                {
                    skippedFiles++;
                }
                catch (RegexMatchTimeoutException exception)
                {
                    return SearchError(arguments, "regex_timeout", Bound(exception.Message));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    skippedFiles++;
                }
                // Invalid UTF-8 or a growing file may exhaust the allowance on
                // an exceptional path. Do not let that bypass scan truncation.
                if (scannedBytes > MaxSearchAggregateBytes)
                {
                    truncated = true;
                    break;
                }
            }
            truncated |= state.LimitReached;
            skippedFiles += state.SkippedEntries;
            var warning = truncated
                ? "Search was incomplete because a scan or result bound was reached. " +
                  "Narrow path, glob, or query and retry before treating omitted matches as absent."
                : null;
            return new SearchFileResult(
                "success", truncated ? "truncated" : "ok", arguments.Path,
                arguments.Query, arguments.Glob, arguments.Regex,
                arguments.CaseSensitive, arguments.IncludeHidden,
                matches, truncated, arguments.Limit,
                scannedFiles, scannedBytes, skippedFiles, warning, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return SearchError(arguments, "search_failed", Bound(exception.Message));
        }
    }

    internal static async Task<ReadFileResult> ReadAsync(
        ReadFileArguments arguments,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveFile(arguments.Path, workspace, out var fullPath, out var code, out var message))
            return ReadError(arguments, code!, message!);

        try
        {
            var snapshot = await ReadSnapshotConfinedAsync(
                arguments, fullPath!, workspace, cancellationToken);
            var bytes = snapshot.ContentWindow;
            var metadata = snapshot.Metadata;
            if (arguments.Encoding != "utf8")
            {
                var start = arguments.StartByte ?? 0;
                if (start > metadata.SizeBytes)
                    return ReadError(arguments, "invalid_byte_offset",
                        $"file_read argument 'start_byte' exceeds the {metadata.SizeBytes}-byte file size.", metadata);
                var length = Math.Min(bytes.Length, BinaryReadLimit(arguments.Encoding));
                var end = start + length;
                var more = end < metadata.SizeBytes;
                var encoded = arguments.Encoding == "hex"
                    ? Convert.ToHexString(bytes.AsSpan(0, length)).ToLowerInvariant()
                    : Convert.ToBase64String(bytes, 0, length);
                return new ReadFileResult(
                    "success", more ? "truncated" : "ok", arguments.Path, encoded,
                    null, null, null, null, more, null, metadata, null,
                    ContentTruncated: more,
                    Warning: more ? $"Encoded content was truncated; continue at raw byte {end}." : null,
                    RequestedStartByte: arguments.StartByte, ReturnedStartByte: start,
                    ReturnedEndByte: end, NextByte: more ? end : null, Encoding: arguments.Encoding);
            }
            if (arguments.StartByte is int requestedStartByte)
            {
                if (requestedStartByte > metadata.SizeBytes)
                    return ReadError(arguments, "invalid_byte_offset",
                        $"file_read argument 'start_byte' exceeds the {metadata.SizeBytes}-byte file size.", metadata);
                if (requestedStartByte < metadata.SizeBytes
                    && bytes.Length > 0 && IsUtf8Continuation(bytes[0]))
                    return ReadError(arguments, "invalid_byte_offset",
                        "file_read argument 'start_byte' must be at a UTF-8 code-point boundary.", metadata);

                var byteModeContentBytes = Utf8PrefixLength(bytes, 0, MaxReadContentBytes);
                var byteModeEnd = requestedStartByte + byteModeContentBytes;
                var hasMore = byteModeEnd < metadata.SizeBytes;
                var byteModeContent = StrictUtf8.GetString(bytes, 0, byteModeContentBytes);
                return new ReadFileResult(
                    "success", hasMore ? "truncated" : "ok", arguments.Path, byteModeContent,
                    null, null,
                    null, null, hasMore, null, metadata, null, hasMore,
                    hasMore
                        ? $"Content was truncated to the {MaxReadContentBytes}-byte maximum without splitting UTF-8; continue at byte {byteModeEnd}."
                        : null,
                    arguments.StartByte, requestedStartByte, byteModeEnd,
                    hasMore ? byteModeEnd : null);
            }

            if (arguments.StartLine > metadata.TotalLines)
            {
                var emptyFileDefaultRange = metadata.TotalLines == 0
                    && arguments.StartLine == 1
                    && arguments.EndLine is null;
                return new ReadFileResult(
                    "success", emptyFileDefaultRange ? "ok" : "range_out_of_bounds",
                    arguments.Path, "", arguments.StartLine, arguments.EndLine,
                    null, null, false, null, metadata, null,
                    Warning: emptyFileDefaultRange
                        ? null
                        : $"Requested start_line {arguments.StartLine} exceeds the file's {metadata.TotalLines} lines.",
                    RequestedStartByte: null,
                    ReturnedStartByte: checked((int)metadata.SizeBytes),
                    ReturnedEndByte: checked((int)metadata.SizeBytes));
            }

            var lastRequested = arguments.EndLine is int requestedEnd
                ? Math.Min(requestedEnd, metadata.TotalLines)
                : metadata.TotalLines;
            var requestedLineCount = lastRequested - arguments.StartLine + 1;
            var completedLines = 0;
            var contentBytes = 0;
            for (var index = 0; index < bytes.Length && index < MaxReadContentBytes; index++)
            {
                if (bytes[index] != (byte)'\n') continue;
                completedLines++;
                contentBytes = index + 1;
                if (completedLines == requestedLineCount) break;
            }

            var startByte = checked((int)snapshot.ContentStartByte);
            var windowReachedEnd = snapshot.ContentStartByte + bytes.Length >= metadata.SizeBytes;
            if (completedLines < requestedLineCount
                && windowReachedEnd
                && bytes.Length <= MaxReadContentBytes
                && contentBytes < bytes.Length)
            {
                completedLines++;
                contentBytes = bytes.Length;
            }
            if (completedLines == 0)
            {
                var prefixBytes = Utf8PrefixLength(bytes, 0, MaxReadContentBytes);
                var prefixContent = StrictUtf8.GetString(bytes, 0, prefixBytes);
                return new ReadFileResult(
                    "success", "truncated", arguments.Path, prefixContent,
                    arguments.StartLine, arguments.EndLine,
                    arguments.StartLine, arguments.StartLine, true,
                    null,
                    metadata, null, true,
                    $"Content was truncated to the {MaxReadContentBytes}-byte maximum without splitting UTF-8. "
                    + $"Line {arguments.StartLine} itself exceeds that maximum; continue at byte {startByte + prefixBytes}.",
                    null, startByte, startByte + prefixBytes, startByte + prefixBytes);
            }

            var returnedEnd = arguments.StartLine + completedLines - 1;
            var content = StrictUtf8.GetString(bytes, 0, contentBytes);
            var nextLine = returnedEnd < metadata.TotalLines ? returnedEnd + 1 : (int?)null;
            var contentTruncated = completedLines < requestedLineCount;
            var rangeClamped = arguments.EndLine is int explicitEnd
                && explicitEnd > metadata.TotalLines;
            var endByte = startByte + contentBytes;
            return new ReadFileResult(
                "success", contentTruncated ? "truncated" : rangeClamped ? "range_clamped" : "ok",
                arguments.Path, content,
                arguments.StartLine, arguments.EndLine,
                arguments.StartLine, returnedEnd,
                nextLine is not null, nextLine, metadata, null, contentTruncated,
                contentTruncated
                    ? $"Content was truncated to the {MaxReadContentBytes}-byte maximum without splitting UTF-8; continue at line {nextLine}."
                    : rangeClamped
                        ? $"Requested end_line {arguments.EndLine} exceeds the file's {metadata.TotalLines} lines; returned through line {returnedEnd}."
                        : null,
                null, startByte, endByte, contentTruncated ? endByte : null);
        }
        catch (FileSizeLimitException exception)
        {
            return ReadError(arguments, "file_too_large", exception.Message);
        }
        catch (DecoderFallbackException)
        {
            return ReadError(arguments, "invalid_utf8", "File is not valid UTF-8 text; use encoding hex or base64 to read binary data.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ReadError(arguments, "read_failed", Bound(exception.Message));
        }
    }

    internal static async Task<EditFileResult> EditAsync(
        EditFileArguments arguments,
        string workspace,
        CancellationToken cancellationToken = default,
        Func<Task>? beforeRevalidation = null)
    {
        if (!TryResolveFile(arguments.Path, workspace, out var fullPath, out var code, out var message))
            return EditError(arguments, code!, message!);
        if (HasReparsePoint(fullPath!, workspace))
            return EditError(arguments, "invalid_path", "Path contains a symbolic link or reparse point.");

        await using var editLock = await AcquirePathLockAsync(fullPath!, cancellationToken);
        WorkspaceFileSystem.DirectoryHandle directory;
        try
        {
            directory = WorkspaceFileSystem.OpenParent(
                workspace, arguments.Path, createParents: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return EditError(arguments, "read_failed", Bound(exception.Message));
        }

        using (directory)
        {
            byte[] currentBytes;
            string currentText;
            try
            {
                currentBytes = await ReadAllBytesConfinedAsync(directory, cancellationToken);
                currentText = StrictUtf8.GetString(currentBytes);
                _ = StrictUtf8.GetByteCount(arguments.OldText);
                _ = StrictUtf8.GetByteCount(arguments.NewText);
            }
            catch (Exception exception) when (exception is DecoderFallbackException or EncoderFallbackException)
            {
                return EditError(arguments, "invalid_utf8", "File and edit text must be valid UTF-8 text.");
            }
            catch (FileSizeLimitException exception)
            {
                return EditError(arguments, "file_too_large", exception.Message);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return EditError(arguments, "read_failed", Bound(exception.Message));
            }

            var currentHash = Sha256(currentBytes);
            var exactRevision = currentHash == arguments.ExpectedSha256;
            var strategy = exactRevision
                ? "exact_revision"
                : arguments.RequireSha256Match ? "strict_revision" : "unique_relocation";
            if (!exactRevision && arguments.RequireSha256Match)
            {
                return new EditFileResult(
                    "conflict", "stale_sha", arguments.Path, arguments.ExpectedSha256,
                    currentHash, null, strategy, false,
                    currentBytes.Length, currentBytes.Length,
                    "expected_sha256 does not match the current file; strict revision matching prevented the edit.");
            }
            var occurrences = CountOccurrences(currentText, arguments.OldText);
            if (occurrences != 1)
            {
                var suffix = occurrences == 0 ? "missing_match" : "duplicate_match";
                return new EditFileResult(
                    "conflict", suffix,
                    arguments.Path, arguments.ExpectedSha256, currentHash, null, strategy,
                    false, currentBytes.Length, currentBytes.Length,
                    occurrences == 0
                        ? exactRevision
                            ? "old_text was not found exactly; read the file and provide an exact unique target."
                            : "expected_sha256 is stale and old_text is no longer present; read the current file and retry with its current SHA-256."
                        : exactRevision
                            ? "old_text occurs more than once; provide a longer exact unique target."
                            : "expected_sha256 is stale and old_text now occurs more than once; read the current file and retry with a longer exact unique target and its current SHA-256.");
            }

            if (arguments.OldText == arguments.NewText)
            {
                return new EditFileResult(
                    "noop", "already_applied", arguments.Path, arguments.ExpectedSha256,
                    currentHash, currentHash, strategy, false,
                    currentBytes.Length, currentBytes.Length,
                    "old_text and new_text are identical; the file was not rewritten.");
            }

            var replacementBytes = (long)currentBytes.Length
                - StrictUtf8.GetByteCount(arguments.OldText) + StrictUtf8.GetByteCount(arguments.NewText);
            if (replacementBytes > MaxMutationFileBytes)
                return EditError(arguments, "file_too_large",
                    $"Replacement would exceed the {MaxMutationFileBytes}-byte mutation limit; no file was written.",
                    currentHash, strategy);

            var matchAt = currentText.IndexOf(arguments.OldText, StringComparison.Ordinal);
            var newContent = string.Concat(
                currentText.AsSpan(0, matchAt),
                arguments.NewText,
                currentText.AsSpan(matchAt + arguments.OldText.Length));
            byte[] newBytes;
            try { newBytes = StrictUtf8.GetBytes(newContent); }
            catch (EncoderFallbackException)
            {
                return EditError(arguments, "invalid_utf8", "Replacement text is not valid UTF-8 text.", currentHash);
            }

            var temporaryName = $".harness-{Guid.NewGuid():N}.tmp";
            Exception? operationFailure = null;
            var published = false;
            try
            {
                await using (var temporary = directory.CreateNewFile(temporaryName))
                {
                    await temporary.WriteAsync(newBytes, cancellationToken);
                    await temporary.FlushAsync(cancellationToken);
                    await using var source = directory.OpenFileForRead();
                    WorkspaceFileSystem.DirectoryHandle.PreserveMode(source, temporary);
                }
                if (beforeRevalidation is not null) await beforeRevalidation();

                byte[] revalidatedBytes;
                try
                {
                    revalidatedBytes = await ReadAllBytesConfinedAsync(directory, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return EditError(
                        arguments, "race_conflict", Bound(exception.Message), currentHash, strategy);
                }
                if (!revalidatedBytes.AsSpan().SequenceEqual(currentBytes))
                {
                    return new EditFileResult(
                        "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                        Sha256(revalidatedBytes), null, strategy, false,
                        revalidatedBytes.Length, revalidatedBytes.Length,
                        "File changed while the edit was being prepared; no replacement was made.");
                }

                if (!TryResolveFile(
                        arguments.Path, workspace, out var revalidatedPath,
                        out var revalidatedCode, out var revalidatedMessage)
                    || !StringComparer.Ordinal.Equals(revalidatedPath, fullPath)
                    || HasReparsePoint(revalidatedPath!, workspace)
                    || !directory.IsCurrentParent(workspace, arguments.Path))
                {
                    return new EditFileResult(
                        "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                        currentHash, null, strategy, false,
                        currentBytes.Length, currentBytes.Length,
                        revalidatedCode is null
                            ? "File path changed while the edit was being prepared."
                            : $"File path changed while the edit was being prepared: {revalidatedMessage}");
                }

                // Revalidate mutable staging input at publication too: another
                // workspace writer can replace its name with a directory/link.
                // The confined opener rejects those instead of publishing a
                // non-file while reporting the original UTF-8 payload as edited.
                using (directory.OpenFileForRead(temporaryName)) { }
                directory.Publish(temporaryName, overwrite: true);
                published = true;
                return new EditFileResult(
                    "success", "edited", arguments.Path, arguments.ExpectedSha256,
                    currentHash, Sha256(newBytes), strategy, true,
                    currentBytes.Length, newBytes.Length, null);
            }
            catch (OperationCanceledException exception) { operationFailure = exception; throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                operationFailure = exception;
                return new EditFileResult(
                    "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                    currentHash, null, strategy, false,
                    currentBytes.Length, currentBytes.Length,
                    $"File could not be atomically replaced after revalidation: {Bound(exception.Message)}");
            }
            catch (Exception exception) { operationFailure = exception; throw; }
            finally
            {
                WorkspaceFileSystem.CleanupTemporaryFile(directory, temporaryName, operationFailure, published);
            }
        }
    }

    internal static async Task<CreateFileResult> CreateAsync(
        CreateFileArguments arguments,
        string workspace,
        CancellationToken cancellationToken = default,
        Func<Task>? beforePublish = null)
    {
        if (!TryResolveWritePath(
                arguments.Path, workspace, out var fullPath, out var code, out var message))
            return CreateError(arguments, code!, message!);

        var targetPath = fullPath!;
        byte[] newBytes;
        try { newBytes = StrictUtf8.GetBytes(arguments.Content); }
        catch (EncoderFallbackException)
        {
            return CreateError(arguments, "invalid_utf8", "Content is not valid UTF-8 text.");
        }

        await using var pathLock = await AcquirePathLockAsync(targetPath, cancellationToken);
        if (arguments.ExpectedSha256 is not null && !File.Exists(targetPath))
        {
            return new CreateFileResult(
                "conflict", "stale_sha", arguments.Path, arguments.ExpectedSha256,
                null, null, null, null,
                "expected_sha256 requires an existing file; no file was written.");
        }

        WorkspaceFileSystem.DirectoryHandle directory;
        try
        {
            directory = WorkspaceFileSystem.OpenParent(
                workspace, arguments.Path, createParents: arguments.ExpectedSha256 is null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CreateError(arguments, "write_failed", Bound(exception.Message));
        }

        using (directory)
        {
            bool existed;
            try { existed = directory.TargetExists(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return CreateError(arguments, "invalid_path", Bound(exception.Message));
            }
            byte[]? currentBytes = null;
            string? currentHash = null;
            if (existed)
            {
                try
                {
                    currentBytes = await ReadAllBytesConfinedAsync(directory, cancellationToken);
                    currentHash = Sha256(currentBytes);
                    if (arguments.ExpectedSha256 is not null)
                        _ = StrictUtf8.GetString(currentBytes);
                }
                catch (DecoderFallbackException)
                {
                    return CreateError(
                        arguments, "invalid_utf8",
                        "Existing file is not valid UTF-8 text.", currentHash);
                }
                catch (FileSizeLimitException exception)
                {
                    return CreateError(arguments, "file_too_large", exception.Message);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return CreateError(arguments, "read_failed", Bound(exception.Message));
                }
            }

            if (arguments.ExpectedSha256 is not null)
            {
                if (!existed)
                {
                    return new CreateFileResult(
                        "conflict", "stale_sha", arguments.Path, arguments.ExpectedSha256,
                        null, null, null, null,
                        "expected_sha256 requires an existing file; no file was written.");
                }
                if (currentHash != arguments.ExpectedSha256)
                {
                    return new CreateFileResult(
                        "conflict", "stale_sha", arguments.Path, arguments.ExpectedSha256,
                        currentHash, null, null, null,
                        "expected_sha256 does not match the current file; no file was written.");
                }
            }
            else if (existed)
            {
                return new CreateFileResult(
                    "conflict", "already_exists", arguments.Path, null,
                    currentHash, null, null, null,
                    "Target already exists; create-only mode does not overwrite files. Read the file and retry with its current SHA-256 to replace it.");
            }

            if (!TryResolveWritePath(
                    arguments.Path, workspace, out var validatedPath, out code, out message)
                || !StringComparer.Ordinal.Equals(validatedPath, targetPath)
                || !directory.IsCurrentParent(workspace, arguments.Path))
                return CreateError(arguments, code ?? "race_conflict", message ?? "File path changed.");

            var temporaryName = $".harness-{Guid.NewGuid():N}.tmp";
            Exception? operationFailure = null;
            var published = false;
            try
            {
                await using (var temporary = directory.CreateNewFile(temporaryName))
                {
                    await temporary.WriteAsync(newBytes, cancellationToken);
                    await temporary.FlushAsync(cancellationToken);
                    if (existed)
                    {
                        await using var source = directory.OpenFileForRead();
                        WorkspaceFileSystem.DirectoryHandle.PreserveMode(source, temporary);
                    }
                }
                if (beforePublish is not null) await beforePublish();

                if (!TryResolveWritePath(
                        arguments.Path, workspace, out var revalidatedPath,
                        out var revalidatedCode, out var revalidatedMessage)
                    || !StringComparer.Ordinal.Equals(revalidatedPath, targetPath)
                    || !directory.IsCurrentParent(workspace, arguments.Path))
                {
                    return new CreateFileResult(
                        "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                        currentHash, null, null, null,
                        revalidatedCode is null
                            ? "File path changed while the write was being prepared."
                            : $"File path changed while the write was being prepared: {revalidatedMessage}");
                }

                var existsNow = directory.TargetExists();
                byte[]? revalidatedBytes = null;
                if (existsNow)
                {
                    try
                    {
                        revalidatedBytes = await ReadAllBytesConfinedAsync(
                            directory, cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        return CreateError(
                            arguments, "race_conflict", Bound(exception.Message), currentHash);
                    }
                }
                if (existsNow != existed
                    || (existed && !revalidatedBytes!.AsSpan().SequenceEqual(currentBytes)))
                {
                    return new CreateFileResult(
                        "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                        revalidatedBytes is null ? null : Sha256(revalidatedBytes), null, null, null,
                        "File changed while the write was being prepared; no replacement was made.");
                }

                using (directory.OpenFileForRead(temporaryName)) { }
                directory.Publish(temporaryName, overwrite: existed);
                published = true;
                return new CreateFileResult(
                    "success", "written", arguments.Path, arguments.ExpectedSha256,
                    currentHash, existed ? "replaced" : "created", newBytes.LongLength,
                    Sha256(newBytes), null, currentBytes?.LongLength ?? 0);
            }
            catch (OperationCanceledException exception) { operationFailure = exception; throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                operationFailure = exception;
                return new CreateFileResult(
                    "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                    currentHash, null, null, null,
                    $"File could not be atomically published: {Bound(exception.Message)}");
            }
            catch (Exception exception) { operationFailure = exception; throw; }
            finally
            {
                WorkspaceFileSystem.CleanupTemporaryFile(directory, temporaryName, operationFailure, published);
            }
        }
    }

    private static async ValueTask<PathLockLease> AcquirePathLockAsync(
        string path,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var pathLock = PathLocks.GetOrAdd(path, static _ => new PathLock());
            lock (pathLock.Gate)
            {
                if (pathLock.Retired) continue;
                pathLock.References++;
            }

            try
            {
                await pathLock.Semaphore.WaitAsync(cancellationToken);
                return new PathLockLease(path, pathLock);
            }
            catch
            {
                ReleasePathLockReference(path, pathLock, releaseSemaphore: false);
                throw;
            }
        }
    }

    private static void ReleasePathLockReference(string path, PathLock pathLock, bool releaseSemaphore)
    {
        if (releaseSemaphore) pathLock.Semaphore.Release();
        lock (pathLock.Gate)
        {
            pathLock.References--;
            if (pathLock.References != 0) return;
            pathLock.Retired = true;
            if (((ICollection<KeyValuePair<string, PathLock>>)PathLocks)
                .Remove(new KeyValuePair<string, PathLock>(path, pathLock)))
                pathLock.Semaphore.Dispose();
        }
    }

    private sealed class PathLock
    {
        internal object Gate { get; } = new();
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int References { get; set; }
        internal bool Retired { get; set; }
    }

    private sealed class PathLockLease(string path, PathLock pathLock) : IAsyncDisposable
    {
        private PathLock? _pathLock = pathLock;

        public ValueTask DisposeAsync()
        {
            var current = Interlocked.Exchange(ref _pathLock, null);
            if (current is not null) ReleasePathLockReference(path, current, releaseSemaphore: true);
            return ValueTask.CompletedTask;
        }
    }

    internal static string ProviderContent(ReadFileResult result)
    {
        var content = result.Encoding == "utf8" && result.ContentTruncated && result.NextByte is int nextByte
            ? result.Content + TruncationSentinel(result, nextByte)
            : result.Content;
        return JsonSerializer.Serialize(new
        {
            outcome = result.Outcome,
            code = result.Code,
            path = result.Path,
            encoding = result.Encoding,
            content,
            requested_start_line = result.RequestedStartLine,
            requested_end_line = result.RequestedEndLine,
            requested_start_byte = result.RequestedStartByte,
            returned_start_line = result.ReturnedStartLine,
            returned_end_line = result.ReturnedEndLine,
            returned_start_byte = result.ReturnedStartByte,
            returned_end_byte = result.ReturnedEndByte,
            has_more = result.HasMore,
            next_line = result.NextLine,
            next_byte = result.NextByte,
            content_bytes = Encoding.UTF8.GetByteCount(result.Content),
            provider_content_bytes = Encoding.UTF8.GetByteCount(content),
            max_content_bytes = MaxReadContentBytes,
            content_truncated = result.ContentTruncated,
            warning = result.Warning,
            metadata = result.Metadata is null ? null : new
            {
                size_bytes = result.Metadata.SizeBytes,
                modified_utc = result.Metadata.ModifiedUtc,
                sha256 = result.Metadata.Sha256,
                total_lines = result.Encoding == "utf8" ? result.Metadata.TotalLines : (int?)null,
                final_newline = result.Encoding == "utf8" ? result.Metadata.FinalNewline : (bool?)null,
                bom = result.Encoding == "utf8" ? result.Metadata.Bom : (bool?)null
            },
            error = result.Error
        });
    }

    private static string TruncationSentinel(ReadFileResult result, int nextByte) =>
        $"\n[HARNESS_TRUNCATED sha256={result.Metadata!.Sha256} " +
        $"next_start_byte={nextByte} total_bytes={result.Metadata.SizeBytes}]";

    internal static string ProviderContent(EditFileResult result) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome,
        code = result.Code,
        path = result.Path,
        expected_sha256 = result.ExpectedSha256,
        before_sha256 = result.CurrentSha256,
        after_sha256 = result.NewSha256,
        strategy = result.Strategy,
        changed = result.Changed,
        old_bytes = result.OldBytes,
        new_bytes = result.NewBytes,
        error = result.Error
    });

    internal static string ProviderContent(CreateFileResult result) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome,
        code = result.Code,
        path = result.Path,
        expected_sha256 = result.ExpectedSha256,
        current_sha256 = result.CurrentSha256,
        operation = result.Operation,
        old_bytes = result.OldBytes,
        bytes_written = result.BytesWritten,
        sha256 = result.Sha256,
        error = result.Error
    });

    internal static string ProviderContent(ListFileResult result) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome,
        code = result.Code,
        path = result.Path,
        entries = result.Entries.Select(entry => new
        {
            path = entry.Path,
            type = entry.Type
        }),
        truncated = result.Truncated,
        limit = result.Limit,
        scanned_entries = result.ScannedEntries,
        skipped_entries = result.SkippedEntries,
        error = result.Error
    });

    internal static string ProviderContent(SearchFileResult result) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome,
        code = result.Code,
        path = result.Path,
        query = result.Query,
        glob = result.Glob,
        regex = result.Regex,
        case_sensitive = result.CaseSensitive,
        include_hidden = result.IncludeHidden,
        matches = result.Matches.Select(match => new
        {
            path = match.Path,
            line = match.Line,
            text = match.Text
        }),
        truncated = result.Truncated,
        limit = result.Limit,
        scanned_files = result.ScannedFiles,
        scanned_bytes = result.ScannedBytes,
        skipped_files = result.SkippedFiles,
        warning = result.Warning,
        error = result.Error
    });

    private static ReadFileResult ReadError(
        ReadFileArguments arguments,
        string code,
        string error,
        FileMetadata? metadata = null) =>
        new("error", code, arguments.Path, "",
            arguments.Encoding == "utf8" && arguments.StartByte is null ? arguments.StartLine : null,
            arguments.Encoding == "utf8" && arguments.StartByte is null ? arguments.EndLine : null,
            null, null, false, null, metadata, error,
            RequestedStartByte: arguments.StartByte, Encoding: arguments.Encoding);

    private static EditFileResult EditError(
        EditFileArguments arguments,
        string code,
        string error,
        string? currentHash = null,
        string? strategy = null) =>
        new("error", code, arguments.Path, arguments.ExpectedSha256, currentHash, null,
            strategy, false, null, null, error);

    private static CreateFileResult CreateError(
        CreateFileArguments arguments,
        string code,
        string error,
        string? currentHash = null) =>
        new("error", code, arguments.Path, arguments.ExpectedSha256, currentHash,
            null, null, null, error);

    private static ListFileResult ListError(
        ListFileArguments arguments,
        string code,
        string error) =>
        new("error", code, arguments.Path, [], false, arguments.Limit, 0, 0, error);

    private static SearchFileResult SearchError(
        SearchFileArguments arguments,
        string code,
        string error) =>
        new("error", code, arguments.Path, arguments.Query, arguments.Glob,
            arguments.Regex, arguments.CaseSensitive, arguments.IncludeHidden,
            [], false, arguments.Limit, 0, 0, 0, null, error);

    private static bool TryResolveDiscoveryPath(
        string relativePath,
        string workspace,
        bool requireDirectory,
        out string? fullPath,
        out string? code,
        out string? message)
    {
        if (!TryResolveCandidate(relativePath, workspace, out fullPath, out code, out message))
            return false;
        try
        {
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                code = "not_found";
                message = "Path does not exist.";
                fullPath = null;
                return false;
            }
            if (requireDirectory && !Directory.Exists(fullPath))
            {
                code = "not_directory";
                message = "Path identifies a file, not a directory.";
                fullPath = null;
                return false;
            }
            if (HasReparsePoint(fullPath!, workspace))
            {
                code = "invalid_path";
                message = "Path contains a symbolic link or reparse point.";
                fullPath = null;
                return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            code = "invalid_path";
            message = Bound(exception.Message);
            fullPath = null;
            return false;
        }
    }

    internal static IEnumerable<WorkspaceEntry> EnumerateWorkspaceEntries(
        string fullPath,
        string workspace,
        bool recursive,
        bool includeHidden,
        WorkspaceScanState state,
        CancellationToken cancellationToken,
        bool includeRootFile = false,
        bool breadthFirst = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (File.Exists(fullPath))
        {
            if (!includeRootFile || !state.TryReserveEntry()) yield break;
            state.VisitedEntries++;
            var relative = NormalizeRelativePath(Path.GetRelativePath(workspaceRoot, fullPath));
            yield return new WorkspaceEntry(
                relative, Path.GetFileName(fullPath), Path.GetFileName(fullPath), "file");
            yield break;
        }

        var rootRelative = NormalizeRelativePath(Path.GetRelativePath(workspaceRoot, fullPath));
        var pending = new LinkedList<WorkspaceEntry>();
        AddChildren(rootRelative, "");
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.VisitedEntries >= state.MaximumEntries)
            {
                state.LimitReached = true;
                yield break;
            }

            var entry = pending.First!.Value;
            pending.RemoveFirst();
            state.VisitedEntries++;
            if (!includeHidden && entry.Name.StartsWith('.'))
                continue;

            yield return entry;

            if (recursive && entry.Type == "directory")
                AddChildren(entry.WorkspaceRelativePath, entry.MatchRelativePath);
        }

        void AddChildren(string workspaceRelativeDirectory, string matchRelativeDirectory)
        {
            var entries = new List<WorkspaceEntry>();
            try
            {
                using var descriptor = WorkspaceFileSystem.OpenDirectory(
                    workspace, workspaceRelativeDirectory);
                var children = new DirectoryInfo(
                        $"/proc/self/fd/{descriptor.DangerousGetHandle().ToInt32()}")
                    .EnumerateFileSystemInfos();
                foreach (var child in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Bound discovery before materializing metadata or queuing descendants.
                    // Failed attribute reads also consume work; queued entries share this budget.
                    if (!state.TryReserveEntry()) break;
                    FileAttributes attributes;
                    try
                    {
                        attributes = child.Attributes;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        state.SkippedEntries++;
                        continue;
                    }
                    var type = (attributes & FileAttributes.ReparsePoint) != 0
                        ? "symlink"
                        : (attributes & FileAttributes.Directory) != 0
                            ? "directory"
                            : "file";
                    var workspaceRelative = workspaceRelativeDirectory == "."
                        ? child.Name
                        : $"{workspaceRelativeDirectory}/{child.Name}";
                    var matchRelative = string.IsNullOrEmpty(matchRelativeDirectory)
                        ? child.Name
                        : $"{matchRelativeDirectory}/{child.Name}";
                    entries.Add(new WorkspaceEntry(
                        workspaceRelative, matchRelative, child.Name, type));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                state.SkippedEntries++;
                return;
            }

            entries.Sort(static (left, right) =>
                StringComparer.Ordinal.Compare(left.Name, right.Name));
            if (breadthFirst)
            {
                foreach (var entry in entries) pending.AddLast(entry);
            }
            else
            {
                for (var index = entries.Count - 1; index >= 0; index--)
                    pending.AddFirst(entries[index]);
            }
        }
    }

    private static bool MatchesGlob(string? glob, string path) =>
        glob is null || FileSystemName.MatchesSimpleExpression(
            glob.AsSpan(), path.AsSpan(), ignoreCase: false);

    private static string NormalizeRelativePath(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '/');

    internal static async Task<string> ReadSearchTextAsync(
        Stream stream, int maximumBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, MaxSearchFileBytes);
        using var content = new MemoryStream(checked((int)Math.Min(stream.Length, maximumBytes)));
        var buffer = new byte[Math.Min(81_920, maximumBytes + 1)];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // One extra byte distinguishes EOF at the bound from truncation.
            // The read cannot overshoot by an arbitrary stream buffer or grow
            // to the full per-file limit when the aggregate allowance is smaller.
            var count = (int)Math.Min(buffer.Length, maximumBytes - content.Length + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, count), cancellationToken);
            if (read == 0) break;
            if (content.Length + read > maximumBytes)
                throw new FileSizeLimitException(
                    $"File exceeds the {maximumBytes}-byte remaining search allowance.");
            await content.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        var bytes = content.ToArray();
        var start = bytes.Length >= 3
                    && bytes[0] == 0xef
                    && bytes[1] == 0xbb
                    && bytes[2] == 0xbf
            ? 3
            : 0;
        return StrictUtf8.GetString(bytes, start, bytes.Length - start);
    }

    private static string SearchLine(string line, int matchIndex)
    {
        var totalRunes = RuneCount(line);
        if (totalRunes <= MaxSearchLineCharacters) return line;

        var matchRune = RuneCount(line.AsSpan(0, matchIndex));
        var preferredStart = Math.Max(0, matchRune - MaxSearchLineCharacters / 3);
        bool prefix;
        bool suffix;
        int contentRunes;
        int startRune;
        if (preferredStart == 0)
        {
            prefix = false;
            suffix = true;
            contentRunes = MaxSearchLineCharacters - 1;
            startRune = 0;
        }
        else if (preferredStart + MaxSearchLineCharacters - 1 >= totalRunes)
        {
            prefix = true;
            suffix = false;
            contentRunes = MaxSearchLineCharacters - 1;
            startRune = totalRunes - contentRunes;
        }
        else
        {
            prefix = true;
            suffix = true;
            contentRunes = MaxSearchLineCharacters - 2;
            startRune = preferredStart;
        }
        var builder = new StringBuilder(MaxSearchLineCharacters);
        if (prefix) builder.Append('…');
        var enumerator = line.EnumerateRunes().GetEnumerator();
        var index = 0;
        var appended = 0;
        while (enumerator.MoveNext())
        {
            if (index++ < startRune) continue;
            if (appended == contentRunes) break;
            builder.Append(enumerator.Current);
            appended++;
        }
        if (suffix) builder.Append('…');
        return builder.ToString();
    }

    private static int RuneCount(ReadOnlySpan<char> value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes()) count++;
        return count;
    }

    private static bool TryResolveFile(
        string relativePath,
        string workspace,
        out string? fullPath,
        out string? code,
        out string? message)
    {
        if (!TryResolveCandidate(relativePath, workspace, out fullPath, out code, out message))
            return false;
        try
        {
            var candidate = fullPath!;
            if (Directory.Exists(candidate))
            {
                code = "not_file";
                message = "Path identifies a directory, not a file.";
                return false;
            }
            if (!File.Exists(candidate))
            {
                code = "not_found";
                message = "File does not exist.";
                return false;
            }
            if (HasReparsePoint(candidate, workspace))
            {
                code = "invalid_path";
                message = "Path contains a symbolic link or reparse point.";
                fullPath = null;
                return false;
            }
            fullPath = candidate;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            code = "invalid_path";
            message = Bound(exception.Message);
            fullPath = null;
            return false;
        }
    }

    private static bool TryResolveWritePath(
        string relativePath,
        string workspace,
        out string? fullPath,
        out string? code,
        out string? message)
    {
        if (!TryResolveCandidate(relativePath, workspace, out fullPath, out code, out message))
            return false;
        try
        {
            if (Directory.Exists(fullPath))
            {
                code = "not_file";
                message = "Path identifies a directory, not a file.";
                fullPath = null;
                return false;
            }
            if (HasReparsePoint(fullPath!, workspace))
            {
                code = "invalid_path";
                message = "Path contains a symbolic link or reparse point.";
                fullPath = null;
                return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            code = "invalid_path";
            message = Bound(exception.Message);
            fullPath = null;
            return false;
        }
    }

    private static bool TryResolveCandidate(
        string relativePath,
        string workspace,
        out string? fullPath,
        out string? code,
        out string? message)
    {
        fullPath = null;
        code = null;
        message = null;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            code = "invalid_path";
            message = "Path must be nonempty.";
            return false;
        }
        if (Path.IsPathFullyQualified(relativePath))
        {
            code = "invalid_path";
            message = "Path must be relative to the agent workspace.";
            return false;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            var candidate = Path.GetFullPath(Path.Combine(root, relativePath));
            var prefix = root + Path.DirectorySeparatorChar;
            if (!string.Equals(candidate, root, StringComparison.Ordinal)
                && !candidate.StartsWith(prefix, StringComparison.Ordinal))
            {
                code = "path_outside_workspace";
                message = "Path escapes the agent workspace.";
                return false;
            }
            fullPath = candidate;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            code = "invalid_path";
            message = Bound(exception.Message);
            return false;
        }
    }

    private static bool HasReparsePoint(string path, string workspace)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return true;
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var component in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (!File.Exists(current) && !Directory.Exists(current)) break;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }

    private static FileStream OpenWorkspaceFileForRead(string relativePath, string workspace) =>
        WorkspaceFileSystem.OpenFileForRead(relativePath, workspace);

    private static async Task<byte[]> ReadAllBytesConfinedAsync(
        WorkspaceFileSystem.DirectoryHandle directory,
        CancellationToken cancellationToken)
    {
        await using var stream = directory.OpenFileForRead();
        return await ReadAllBytesAsync(stream, cancellationToken);
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        if (stream.Length > MaxMutationFileBytes)
            throw new FileSizeLimitException(
                $"File exceeds the {MaxMutationFileBytes}-byte mutation limit.");
        await using var memory = new MemoryStream(checked((int)stream.Length));
        var buffer = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (memory.Length + read > MaxMutationFileBytes)
                throw new FileSizeLimitException(
                    $"File exceeds the {MaxMutationFileBytes}-byte mutation limit.");
            await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return memory.ToArray();
    }

    private static async Task<ReadSnapshot> ReadSnapshotConfinedAsync(
        ReadFileArguments arguments,
        string fullPath,
        string workspace,
        CancellationToken cancellationToken)
    {
        await using var stream = OpenWorkspaceFileForRead(arguments.Path, workspace);
        var expectedLength = stream.Length;
        if (expectedLength > int.MaxValue)
            throw new FileSizeLimitException(
                $"File exceeds the {int.MaxValue}-byte addressable read limit.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var binary = arguments.Encoding != "utf8";
        var maximumContent = binary ? BinaryReadLimit(arguments.Encoding) : MaxReadContentBytes;
        var decoder = binary ? null : StrictUtf8.GetDecoder();
        var buffer = new byte[81_920];
        // A decoder can carry a partial code point into the next full byte chunk.
        var characters = binary ? [] : new char[StrictUtf8.GetMaxCharCount(buffer.Length)];
        await using var content = new MemoryStream(maximumContent + 1);
        long totalBytes = 0;
        var newlineCount = 0;
        byte lastByte = 0;
        var prefix = new byte[3];
        var prefixLength = 0;
        long? contentStart = arguments.StartByte
            ?? (binary || arguments.StartLine == 1 ? 0 : null);

        while (totalBytes < expectedLength)
        {
            var requested = (int)Math.Min(buffer.Length, expectedLength - totalBytes);
            var read = await stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken);
            if (read == 0)
                throw new IOException("File changed while it was being read.");

            hash.AppendData(buffer, 0, read);
            if (decoder is not null)
                _ = decoder.GetChars(buffer.AsSpan(0, read), characters, flush: false);
            for (var index = 0; !binary && index < read; index++)
            {
                var value = buffer[index];
                if (prefixLength < prefix.Length) prefix[prefixLength++] = value;
                if (value != (byte)'\n') continue;
                newlineCount = checked(newlineCount + 1);
                if (arguments.StartByte is null
                    && newlineCount + 1 == arguments.StartLine)
                    contentStart = totalBytes + index + 1;
            }
            lastByte = buffer[read - 1];

            if (contentStart is long start && content.Length < maximumContent + 1)
            {
                var nextCaptureByte = start + content.Length;
                var chunkEnd = totalBytes + read;
                if (nextCaptureByte < chunkEnd)
                {
                    var chunkOffset = checked((int)Math.Max(0, nextCaptureByte - totalBytes));
                    var available = read - chunkOffset;
                    var remaining = maximumContent + 1 - checked((int)content.Length);
                    var copy = Math.Min(available, remaining);
                    await content.WriteAsync(
                        buffer.AsMemory(chunkOffset, copy), cancellationToken);
                }
            }
            totalBytes += read;
        }
        if (stream.Length != expectedLength)
            throw new IOException("File changed while it was being read.");
        if (decoder is not null)
            _ = decoder.GetChars(ReadOnlySpan<byte>.Empty, characters, flush: true);

        var totalLines = expectedLength == 0
            ? 0
            : lastByte == (byte)'\n' ? newlineCount : checked(newlineCount + 1);
        var metadata = new FileMetadata(
            expectedLength,
            new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero),
            Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
            totalLines,
            expectedLength > 0 && lastByte == (byte)'\n',
            prefixLength == prefix.Length
                && prefix.SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }));
        return new(metadata, contentStart ?? expectedLength, content.ToArray());
    }

    private static int BinaryReadLimit(string encoding) => encoding == "hex"
        ? MaxReadContentBytes / 2 : MaxReadContentBytes / 4 * 3;

    private static int CountOccurrences(string content, string value)
    {
        var count = 0;
        var offset = 0;
        while (offset <= content.Length - value.Length)
        {
            var found = content.IndexOf(value, offset, StringComparison.Ordinal);
            if (found < 0) break;
            count++;
            if (count > 1) break;
            offset = found + 1;
        }
        return count;
    }

    private static bool IsLowerSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool TryParseObject(
        string json,
        string toolName,
        out JsonDocument document,
        out string? error)
    {
        error = null;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException)
        {
            document = null!;
            error = $"{toolName} arguments must be valid JSON.";
            return false;
        }
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            // Names and flat string values decode lazily; reject unpaired escaped
            // surrogates as argument failures before any file operation is selected.
            try
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    _ = property.Name;
                    if (property.Value.ValueKind == JsonValueKind.String)
                        _ = property.Value.GetString();
                }
                return true;
            }
            catch (InvalidOperationException)
            {
                document.Dispose();
                document = null!;
                error = $"{toolName} arguments must contain valid Unicode.";
                return false;
            }
        }
        document.Dispose();
        document = null!;
        error = $"{toolName} arguments must be a JSON object.";
        return false;
    }

    private static bool ValidateProperties(
        JsonElement root,
        string toolName,
        HashSet<string> allowed,
        out string? error)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                error = $"{toolName} arguments contain unsupported property '{Bound(property.Name, 100)}'.";
                return false;
            }
            if (!seen.Add(property.Name))
            {
                error = $"{toolName} arguments contain duplicate property '{property.Name}'.";
                return false;
            }
        }
        error = null;
        return true;
    }

    private static bool TryRequiredString(
        JsonElement root,
        string toolName,
        string name,
        int maxLength,
        bool allowEmpty,
        out string? value,
        out string? error)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            error = $"{toolName} requires string argument '{name}'.";
            return false;
        }
        value = element.GetString()!;
        if ((!allowEmpty && value.Length == 0) || value.Length > maxLength)
        {
            error = allowEmpty
                ? $"{toolName} argument '{name}' must contain at most {maxLength} characters."
                : $"{toolName} argument '{name}' must contain 1 to {maxLength} characters.";
            value = null;
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryOptionalString(
        JsonElement root,
        string toolName,
        string name,
        int maxLength,
        string? defaultValue,
        out string? value,
        out string? error)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            value = defaultValue;
            error = null;
            return true;
        }
        if (element.ValueKind != JsonValueKind.String)
        {
            value = null;
            error = $"{toolName} argument '{name}' must be a string.";
            return false;
        }
        value = element.GetString()!;
        if (value.Length is 0 || value.Length > maxLength || value.Contains('\0'))
        {
            value = null;
            error = $"{toolName} argument '{name}' must contain 1 to {maxLength} non-NUL characters.";
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryOptionalBool(
        JsonElement root,
        string toolName,
        string name,
        bool defaultValue,
        out bool value,
        out string? error)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            value = defaultValue;
            error = null;
            return true;
        }
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            value = defaultValue;
            error = $"{toolName} argument '{name}' must be a boolean.";
            return false;
        }
        value = element.GetBoolean();
        error = null;
        return true;
    }

    private static bool TryOptionalBoundedInt(
        JsonElement root,
        string toolName,
        string name,
        int minimum,
        int maximum,
        int defaultValue,
        out int value,
        out string? error)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            value = defaultValue;
            error = null;
            return true;
        }
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out value)
            || value < minimum
            || value > maximum)
        {
            value = defaultValue;
            error = $"{toolName} argument '{name}' must be a whole number from {minimum} to {maximum}.";
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryOptionalPositiveInt(
        JsonElement root,
        string toolName,
        string name,
        ref int value,
        out string? error)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            error = null;
            return true;
        }
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value) && value >= 1)
        {
            error = null;
            return true;
        }
        error = $"{toolName} argument '{name}' must be a positive integer.";
        return false;
    }

    private static string Bound(string value, int length = 1_000) =>
        TextBounds.BoundDiagnostic(value, length);

    private static int Utf8PrefixLength(byte[] bytes, int start, int maximum)
    {
        var length = Math.Min(maximum, bytes.Length - start);
        if (start + length == bytes.Length) return length;
        while (length > 0 && (bytes[start + length] & 0xc0) == 0x80) length--;
        return length;
    }

    private static bool IsUtf8Continuation(byte value) => (value & 0xc0) == 0x80;

    internal sealed record ReadFileArguments(
        string Path,
        int StartLine,
        int? EndLine,
        int? StartByte = null,
        string Encoding = "utf8");
    internal sealed record EditFileArguments(
        string Path,
        string OldText,
        string NewText,
        string ExpectedSha256,
        bool RequireSha256Match = false);
    internal sealed record CreateFileArguments(string Path, string Content, string? ExpectedSha256 = null);
    internal sealed record ListFileArguments(
        string Path,
        string? Glob,
        bool Recursive,
        bool IncludeHidden,
        int Limit);
    internal sealed record SearchFileArguments(
        string Query,
        string Path,
        string? Glob,
        bool Regex,
        bool CaseSensitive,
        bool IncludeHidden,
        int Limit);
    internal sealed record FileMetadata(
        long SizeBytes,
        DateTimeOffset ModifiedUtc,
        string Sha256,
        int TotalLines,
        bool FinalNewline,
        bool Bom);
    internal sealed record ReadFileResult(
        string Outcome,
        string Code,
        string Path,
        string Content,
        int? RequestedStartLine,
        int? RequestedEndLine,
        int? ReturnedStartLine,
        int? ReturnedEndLine,
        bool HasMore,
        int? NextLine,
        FileMetadata? Metadata,
        string? Error,
        bool ContentTruncated = false,
        string? Warning = null,
        int? RequestedStartByte = null,
        int? ReturnedStartByte = null,
        int? ReturnedEndByte = null,
        int? NextByte = null,
        string Encoding = "utf8");
    internal sealed record EditFileResult(
        string Outcome,
        string Code,
        string Path,
        string ExpectedSha256,
        string? CurrentSha256,
        string? NewSha256,
        string? Strategy,
        bool Changed,
        long? OldBytes,
        long? NewBytes,
        string? Error);
    internal sealed record CreateFileResult(
        string Outcome,
        string Code,
        string Path,
        string? ExpectedSha256,
        string? CurrentSha256,
        string? Operation,
        long? BytesWritten,
        string? Sha256,
        string? Error,
        long? OldBytes = null);
    internal sealed record ListFileEntry(string Path, string Type);
    internal sealed record ListFileResult(
        string Outcome,
        string Code,
        string Path,
        IReadOnlyList<ListFileEntry> Entries,
        bool Truncated,
        int Limit,
        int ScannedEntries,
        int SkippedEntries,
        string? Error);
    internal sealed record SearchFileMatch(string Path, int Line, string Text);
    internal sealed record SearchFileResult(
        string Outcome,
        string Code,
        string Path,
        string Query,
        string? Glob,
        bool Regex,
        bool CaseSensitive,
        bool IncludeHidden,
        IReadOnlyList<SearchFileMatch> Matches,
        bool Truncated,
        int Limit,
        int ScannedFiles,
        long ScannedBytes,
        int SkippedFiles,
        string? Warning,
        string? Error);
    internal sealed record WorkspaceEntry(
        string WorkspaceRelativePath,
        string MatchRelativePath,
        string Name,
        string Type);
    internal sealed class WorkspaceScanState
    {
        internal WorkspaceScanState(int maximumEntries = MaxVisitedEntries)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumEntries);
            MaximumEntries = maximumEntries;
        }

        internal int MaximumEntries { get; }
        internal int EnumeratedEntries { get; private set; }
        internal int VisitedEntries { get; set; }
        internal int SkippedEntries { get; set; }
        internal bool LimitReached { get; set; }

        internal bool TryReserveEntry()
        {
            if (EnumeratedEntries >= MaximumEntries)
            {
                LimitReached = true;
                return false;
            }
            EnumeratedEntries++;
            return true;
        }
    }
    private sealed record ReadSnapshot(
        FileMetadata Metadata,
        long ContentStartByte,
        byte[] ContentWindow);
    private sealed class FileSizeLimitException(string message) : IOException(message);
}
