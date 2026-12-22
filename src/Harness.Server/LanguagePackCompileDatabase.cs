using System.Text.Json;

/// <summary>
/// The root's <c>compile_commands.json</c> as a <c>compile_database</c> project check reads it
/// (docs/language-packs.md#project-checks). clang-tidy prints a compile command's own spelling of
/// each path, relative to the entry's <c>directory</c> (<c>../src/x.cpp</c> from <c>build/</c>),
/// and nothing in its output says which entry a line came from. So the execution container reads the database
/// (bounded, without following a link), resolves every entry's directory (a relative one from the
/// root) and file lexically inside the worktree, refuses entries that leave it, and runs the check
/// once per entry directory with a database of just that directory's entries (absolute directory)
/// in the check's scratch: every relative path of that run's output is then relative to one known
/// directory. The worktree's database is untrusted project data; only validated entries are copied.
/// </summary>
internal sealed class LanguagePackCompileDatabase : IDisposable
{
    internal const string FileName = "compile_commands.json";

    /// <summary>The scratch subdirectory holding the run's database; checks pass it as <see cref="Argument"/> (<c>-p</c>).</summary>
    internal const string ScratchDirectory = "compile-database";

    internal const string Argument = "${scratch}/" + ScratchDirectory;
    internal const int MaximumBytes = 32 << 20;
    internal const int MaximumEntries = 100_000;

    /// <summary>One in-worktree entry: its JSON object and its root-relative directory ("" for the root) and file.</summary>
    internal sealed record Entry(JsonElement Element, string Directory, string File);

    private readonly JsonDocument _document;

    private LanguagePackCompileDatabase(JsonDocument document, IReadOnlyList<Entry> entries, int refused, string? firstRefused)
    {
        _document = document;
        Entries = entries;
        Refused = refused;
        FirstRefused = firstRefused;
    }

    internal IReadOnlyList<Entry> Entries { get; }

    /// <summary>Entries whose directory or file lies outside the worktree: never written to a run's database.</summary>
    internal int Refused { get; }

    internal string? FirstRefused { get; }

    /// <summary>What the result's message says about refused entries, or null when none was refused.</summary>
    internal string? Note => Refused == 0 ? null
        : TextBounds.BoundDiagnostic($"{Refused} {FileName} {(Refused == 1 ? "entry lies" : "entries lie")} outside the worktree and "
                                     + $"{(Refused == 1 ? "was" : "were")} not checked (first: {FirstRefused}).", 500);

    public void Dispose() => _document.Dispose();

    /// <summary>
    /// Reads and validates the database at the root of <paramref name="worktree"/>; null when there is
    /// none. A link, an oversized or malformed database or an invalid entry is an
    /// <see cref="InvalidDataException"/> naming the problem.
    /// </summary>
    internal static LanguagePackCompileDatabase? Read(string worktree)
    {
        byte[] bytes;
        try
        {
            using var root = WorkspaceFileSystem.OpenExistingDirectoryChain(worktree, []);
            using var stream = root.OpenFileForRead(FileName);
            var buffer = new MemoryStream();
            var chunk = new byte[81_920];
            int read;
            while ((read = stream.Read(chunk)) > 0)
            {
                if (buffer.Length + read > MaximumBytes)
                    throw new InvalidDataException($"{FileName} is larger than {MaximumBytes >> 20} MiB.");
                buffer.Write(chunk, 0, read);
            }
            bytes = buffer.ToArray();
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception)) { return null; }
        catch (IOException exception) when (WorkspaceFileSystem.IsSymbolicLinkRefusal(exception))
        {
            throw new InvalidDataException($"{FileName} is a link; the check reads only a regular file at the root.", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"{FileName} could not be read: {exception.Message}", exception);
        }
        return Parse(bytes, worktree);
    }

    internal static LanguagePackCompileDatabase Parse(byte[] bytes, string worktree)
    {
        JsonEscapes.RepairSurrogates(bytes);
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException exception) { throw new InvalidDataException($"{FileName} is not valid JSON: {exception.Message}", exception); }
        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"{FileName} is not a JSON array of compile commands.");
            if (document.RootElement.GetArrayLength() > MaximumEntries)
                throw new InvalidDataException($"{FileName} has more than {MaximumEntries:N0} entries.");
            var entries = new List<Entry>();
            var refused = 0;
            string? firstRefused = null;
            var index = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var (directoryText, fileText) = Validate(element, index++);
                var directory = LanguagePackCheckOutputs.Lexical(worktree, directoryText, relativeBase: "");
                if (directory is { Length: > 0 } && !LanguagePackManifest.IsSafeRelativePath(directory, ProjectCheckItem.MaximumPathCharacters))
                    directory = null;
                var file = directory is null ? null : LanguagePackCheckOutputs.RootRelative(worktree, fileText, directory);
                if (directory is null || file is null)
                {
                    refused++;
                    firstRefused ??= TextBounds.BoundDiagnostic(directory is null ? $"directory {directoryText}" : $"file {fileText} in {directoryText}", 200);
                    continue;
                }
                entries.Add(new Entry(element, directory, file));
            }
            return new LanguagePackCompileDatabase(document, entries, refused, firstRefused);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    // The JSON Compilation Database format: "directory" and "file" strings and either an
    // "arguments" array of strings or a "command" string.
    private static (string Directory, string File) Validate(JsonElement element, int index)
    {
        string Fail(string problem) => throw new InvalidDataException($"{FileName} entry {index} {problem}.");
        if (element.ValueKind != JsonValueKind.Object) Fail("is not an object");
        string Text(string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                                    && value.GetString() is { Length: > 0 } text && !text.Contains('\0')
            ? text
            : Fail($"has no \"{name}\" string");
        var directory = Text("directory");
        var file = Text("file");
        var hasArguments = element.TryGetProperty("arguments", out var arguments);
        if (hasArguments && (arguments.ValueKind != JsonValueKind.Array || arguments.GetArrayLength() == 0
                             || arguments.EnumerateArray().Any(argument => argument.ValueKind != JsonValueKind.String)))
            Fail("has an \"arguments\" value that is not a non-empty array of strings");
        if (!hasArguments) Text("command");
        return (directory, file);
    }

    /// <summary>
    /// The listed files <paramref name="include"/> accepts, distinct and in path order, at most
    /// <paramref name="maximum"/>; the second value says the bound cut the list.
    /// </summary>
    internal (IReadOnlyList<string> Files, bool Truncated) Files(Func<string, bool> include, int maximum)
    {
        var files = Entries.Select(entry => entry.File).Distinct(StringComparer.Ordinal).Where(include).Order(StringComparer.Ordinal).ToList();
        return files.Count > maximum ? (files.Take(maximum).ToArray(), true) : (files, false);
    }

    internal bool Lists(string file) => Entries.Any(entry => entry.File == file);

    /// <summary>
    /// The runs that check <paramref name="files"/>: one per entry directory (in path order) with the
    /// files that directory's entries compile, in the given order. A file compiled in two directories
    /// is checked in both runs, as clang-tidy runs every compile command of a file.
    /// </summary>
    internal IReadOnlyList<(string Directory, IReadOnlyList<string> Files)> Runs(IReadOnlyList<string> files)
    {
        var wanted = files.ToHashSet(StringComparer.Ordinal);
        return Entries.Where(entry => wanted.Contains(entry.File)).GroupBy(entry => entry.Directory, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var compiled = group.Select(entry => entry.File).ToHashSet(StringComparer.Ordinal);
                return (group.Key, (IReadOnlyList<string>)files.Where(compiled.Contains).ToArray());
            }).ToArray();
    }

    /// <summary>
    /// Writes the database of one run: the entries of <paramref name="directory"/> for
    /// <paramref name="files"/>, copied as they are except for an absolute <c>directory</c>.
    /// </summary>
    internal void Write(Stream stream, string worktree, string directory, IReadOnlyList<string> files)
    {
        var wanted = files.ToHashSet(StringComparer.Ordinal);
        var absolute = directory.Length == 0 ? worktree.TrimEnd('/') : worktree.TrimEnd('/') + "/" + directory;
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartArray();
        foreach (var entry in Entries.Where(entry => entry.Directory == directory && wanted.Contains(entry.File)))
        {
            writer.WriteStartObject();
            foreach (var property in entry.Element.EnumerateObject())
            {
                if (property.NameEquals("directory")) writer.WriteString("directory", absolute);
                else property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}
