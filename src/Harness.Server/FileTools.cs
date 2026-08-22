using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class FileTools
{
    internal const string ReadName = "read_file";
    internal const string EditName = "edit_file";
    internal const int MaxPathLength = 4_096;
    internal const int MaxEditTextLength = 30_000;
    internal const int MaxReadContentBytes = 131_072;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EditLocks =
        new(StringComparer.Ordinal);

    internal static readonly object ReadDefinition = new
    {
        type = "function",
        function = new
        {
            name = ReadName,
            description = "Read exact UTF-8 text from a file relative to this agent's workspace. Line numbers are 1-based; content is returned without line-number prefixes.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new
                    {
                        type = "string",
                        minLength = 1,
                        maxLength = MaxPathLength,
                        description = "File path relative to the agent workspace."
                    },
                    start_line = new
                    {
                        type = "integer",
                        minimum = 1,
                        description = "First line to return; defaults to 1."
                    },
                    end_line = new
                    {
                        type = "integer",
                        minimum = 1,
                        description = "Last line to return, inclusive; omit to read until the output bound or end of file."
                    }
                },
                required = new[] { "path" },
                additionalProperties = false
            }
        }
    };

    internal static readonly object EditDefinition = new
    {
        type = "function",
        function = new
        {
            name = EditName,
            description = "Replace exactly one ordinal old_text occurrence in a UTF-8 file relative to this agent's workspace. If expected_sha256 is stale, the edit proceeds only when old_text is still unique.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    path = new
                    {
                        type = "string",
                        minLength = 1,
                        maxLength = MaxPathLength,
                        description = "File path relative to the agent workspace."
                    },
                    old_text = new
                    {
                        type = "string",
                        minLength = 1,
                        maxLength = MaxEditTextLength,
                        description = "Exact nonempty text to replace once."
                    },
                    new_text = new
                    {
                        type = "string",
                        maxLength = MaxEditTextLength,
                        description = "Exact replacement text."
                    },
                    expected_sha256 = new
                    {
                        type = "string",
                        minLength = 64,
                        maxLength = 64,
                        pattern = "^[0-9a-f]{64}$",
                        description = "Lowercase SHA-256 from read_file; stale revisions use exact unique relocation only."
                    }
                },
                required = new[] { "path", "old_text", "new_text", "expected_sha256" },
                additionalProperties = false
            }
        }
    };

    internal static bool TryParseReadArguments(
        string json,
        out ReadFileArguments? arguments,
        out string? error)
    {
        arguments = null;
        if (!TryParseObject(json, ReadName, out var document, out error)) return false;
        using (document)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal) { "path", "start_line", "end_line" };
            if (!ValidateProperties(document.RootElement, ReadName, allowed, out error)) return false;
            if (!TryRequiredString(document.RootElement, ReadName, "path", MaxPathLength, allowEmpty: false,
                    out var path, out error)) return false;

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
                    error = "read_file argument 'end_line' must be a positive integer.";
                    return false;
                }
                endLine = parsedEnd;
            }
            if (endLine < startLine)
            {
                error = "read_file argument 'end_line' must be greater than or equal to 'start_line'.";
                return false;
            }

            arguments = new ReadFileArguments(path!, startLine, endLine);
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
                { "path", "old_text", "new_text", "expected_sha256" };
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
                error = "edit_file argument 'expected_sha256' must be exactly 64 lowercase hexadecimal characters.";
                return false;
            }

            arguments = new EditFileArguments(path!, oldText!, newText!, expectedHash);
            return true;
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
            var bytes = await File.ReadAllBytesAsync(fullPath!, cancellationToken);
            string text;
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                return ReadError(arguments, "invalid_utf8", "File is not valid UTF-8 text.");
            }

            var metadata = Metadata(fullPath!, bytes);
            var lines = FindLines(bytes);
            if (arguments.StartLine > lines.Count)
            {
                return new ReadFileResult(
                    "success", "ok", arguments.Path, "", arguments.StartLine, arguments.EndLine,
                    null, null, false, null, metadata, null);
            }

            var lastRequested = arguments.EndLine is int requestedEnd
                ? Math.Min(requestedEnd, lines.Count)
                : lines.Count;
            var firstIndex = arguments.StartLine - 1;
            var endIndex = firstIndex;
            var contentBytes = 0;
            while (endIndex < lastRequested)
            {
                var line = lines[endIndex];
                var lineBytes = line.End - line.Start;
                if (lineBytes > MaxReadContentBytes && endIndex == firstIndex)
                {
                    return new ReadFileResult(
                        "error", "line_too_large", arguments.Path, "",
                        arguments.StartLine, arguments.EndLine, null, null, true,
                        arguments.StartLine, metadata,
                        $"Line {arguments.StartLine} exceeds the {MaxReadContentBytes}-byte read bound.");
                }
                if (lineBytes > MaxReadContentBytes - contentBytes) break;
                contentBytes += lineBytes;
                endIndex++;
            }

            var returnedEnd = endIndex == firstIndex ? (int?)null : endIndex;
            var startByte = lines[firstIndex].Start;
            var content = returnedEnd is null
                ? ""
                : StrictUtf8.GetString(bytes, startByte, contentBytes);
            var nextLine = returnedEnd is int last && last < lines.Count ? last + 1 : (int?)null;
            return new ReadFileResult(
                "success", "ok", arguments.Path, content,
                arguments.StartLine, arguments.EndLine,
                returnedEnd is null ? null : arguments.StartLine, returnedEnd,
                nextLine is not null, nextLine, metadata, null);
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

        var editLock = EditLocks.GetOrAdd(fullPath!, _ => new SemaphoreSlim(1, 1));
        await editLock.WaitAsync(cancellationToken);
        try
        {
            byte[] currentBytes;
            string currentText;
            try
            {
                currentBytes = await File.ReadAllBytesAsync(fullPath!, cancellationToken);
                currentText = StrictUtf8.GetString(currentBytes);
                _ = StrictUtf8.GetBytes(arguments.OldText);
                _ = StrictUtf8.GetBytes(arguments.NewText);
            }
            catch (Exception exception) when (exception is DecoderFallbackException or EncoderFallbackException)
            {
                return EditError(arguments, "invalid_utf8", "File and edit text must be valid UTF-8 text.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return EditError(arguments, "read_failed", Bound(exception.Message));
            }

            var currentHash = Sha256(currentBytes);
            var exactRevision = currentHash == arguments.ExpectedSha256;
            var strategy = exactRevision ? "exact_revision" : "unique_relocation";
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
                            : "expected_sha256 is stale and old_text is no longer present; read the current file and retry with its current_sha256."
                        : exactRevision
                            ? "old_text occurs more than once; provide a longer exact unique target."
                            : "expected_sha256 is stale and old_text now occurs more than once; read the current file and retry with a longer exact unique target and its current_sha256.");
            }

            if (arguments.OldText == arguments.NewText)
            {
                return new EditFileResult(
                    "noop", "already_applied", arguments.Path, arguments.ExpectedSha256,
                    currentHash, currentHash, strategy, false,
                    currentBytes.Length, currentBytes.Length,
                    "old_text and new_text are identical; the file was not rewritten.");
            }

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

            var directory = Path.GetDirectoryName(fullPath!)!;
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tempPath, newBytes, cancellationToken);
                PreserveMode(fullPath!, tempPath);
                if (beforeRevalidation is not null) await beforeRevalidation();

                byte[] revalidatedBytes;
                try { revalidatedBytes = await File.ReadAllBytesAsync(fullPath!, cancellationToken); }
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
                    || !StringComparer.Ordinal.Equals(revalidatedPath, fullPath))
                {
                    return new EditFileResult(
                        "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                        currentHash, null, strategy, false,
                        currentBytes.Length, currentBytes.Length,
                        revalidatedCode is null
                            ? "File path changed while the edit was being prepared."
                            : $"File path changed while the edit was being prepared: {revalidatedMessage}");
                }

                File.Move(tempPath, revalidatedPath!, overwrite: true);
                return new EditFileResult(
                    "success", "edited", arguments.Path, arguments.ExpectedSha256,
                    currentHash, Sha256(newBytes), strategy, true,
                    currentBytes.Length, newBytes.Length, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new EditFileResult(
                    "conflict", "race_conflict", arguments.Path, arguments.ExpectedSha256,
                    currentHash, null, strategy, false,
                    currentBytes.Length, currentBytes.Length,
                    $"File could not be atomically replaced after revalidation: {Bound(exception.Message)}");
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        finally
        {
            editLock.Release();
        }
    }

    internal static string ProviderContent(ReadFileResult result) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome,
        code = result.Code,
        path = result.Path,
        content = result.Content,
        requested_start_line = result.RequestedStartLine,
        requested_end_line = result.RequestedEndLine,
        returned_start_line = result.ReturnedStartLine,
        returned_end_line = result.ReturnedEndLine,
        has_more = result.HasMore,
        next_line = result.NextLine,
        metadata = result.Metadata is null ? null : new
        {
            size_bytes = result.Metadata.SizeBytes,
            modified_utc = result.Metadata.ModifiedUtc,
            sha256 = result.Metadata.Sha256,
            total_lines = result.Metadata.TotalLines,
            final_newline = result.Metadata.FinalNewline,
            bom = result.Metadata.Bom
        },
        error = result.Error
    });

    internal static string ProviderContent(EditFileResult result) => JsonSerializer.Serialize(new
    {
        outcome = result.Outcome,
        code = result.Code,
        path = result.Path,
        expected_sha256 = result.ExpectedSha256,
        current_sha256 = result.CurrentSha256,
        new_sha256 = result.NewSha256,
        strategy = result.Strategy,
        changed = result.Changed,
        old_bytes = result.OldBytes,
        new_bytes = result.NewBytes,
        error = result.Error
    });

    private static ReadFileResult ReadError(ReadFileArguments arguments, string code, string error) =>
        new("error", code, arguments.Path, "", arguments.StartLine, arguments.EndLine,
            null, null, false, null, null, error);

    private static EditFileResult EditError(
        EditFileArguments arguments,
        string code,
        string error,
        string? currentHash = null,
        string? strategy = null) =>
        new("error", code, arguments.Path, arguments.ExpectedSha256, currentHash, null,
            strategy, false, null, null, error);

    private static bool TryResolveFile(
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
            if (!candidate.StartsWith(prefix, StringComparison.Ordinal))
            {
                code = "path_outside_workspace";
                message = "Path escapes the agent workspace.";
                return false;
            }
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

    private static FileMetadata Metadata(string path, byte[] bytes) => new(
        bytes.LongLength,
        new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero),
        Sha256(bytes),
        CountLines(bytes),
        bytes.Length > 0 && bytes[^1] == (byte)'\n',
        bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));

    private static List<LineRange> FindLines(byte[] bytes)
    {
        var lines = new List<LineRange>();
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n') continue;
            lines.Add(new LineRange(start, index + 1));
            start = index + 1;
        }
        if (start < bytes.Length) lines.Add(new LineRange(start, bytes.Length));
        return lines;
    }

    private static int CountLines(byte[] bytes)
    {
        var count = bytes.Count(value => value == (byte)'\n');
        return bytes.Length > 0 && bytes[^1] != (byte)'\n' ? checked(count + 1) : count;
    }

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

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void PreserveMode(string source, string destination)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
    }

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
        if (document.RootElement.ValueKind == JsonValueKind.Object) return true;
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
        value.Length <= length ? value : value[..length];

    internal sealed record ReadFileArguments(string Path, int StartLine, int? EndLine);
    internal sealed record EditFileArguments(string Path, string OldText, string NewText, string ExpectedSha256);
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
        int RequestedStartLine,
        int? RequestedEndLine,
        int? ReturnedStartLine,
        int? ReturnedEndLine,
        bool HasMore,
        int? NextLine,
        FileMetadata? Metadata,
        string? Error);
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
    private sealed record LineRange(int Start, int End);
}
