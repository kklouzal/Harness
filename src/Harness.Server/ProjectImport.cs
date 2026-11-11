/// <summary>
/// Import by copy (PHASE2-DESIGN D3): the server copies a subtree of the owner's agent workspace
/// into a project worktree on owned descriptors. Nothing is followed: every directory is opened
/// with symbolic links refused, a symbolic link is recreated as a link with its literal target,
/// and special files are skipped. Harness runtime directories and nested repositories are not
/// project content. The copy is bounded in entries, bytes and depth; exceeding a bound fails the
/// whole import rather than producing a partial project.
/// </summary>
internal static class ProjectImport
{
    internal const int MaximumEntries = 200_000;
    internal const long MaximumBytes = 8L * 1024 * 1024 * 1024;
    internal const int MaximumDepth = 64;
    private const int MaximumSourcePathLength = 1024;

    // Runtime state of an agent workspace or worktree root (D3), skipped at the source root.
    private static readonly string[] RootRuntimeEntries = [".home", ".tmp", ".tools"];
    private static readonly string[] RootHarnessRuntimeEntries = ["exec-output", "exec-jobs", "inbox", "outbox"];
    // The agent workspace's own managed attachment areas (inbox/, outbox/) when the whole
    // workspace is imported; inside a subdirectory such names are ordinary content.
    private static readonly string[] WorkspaceRootAttachmentAreas = ["inbox", "outbox"];

    internal sealed record Result(long Files, long Directories, long SymbolicLinks, long Bytes, long SkippedSpecial,
        long SkippedRuntime, long SkippedRepositories);

    internal sealed class ImportException(string message) : Exception(message);

    /// <summary>
    /// Normalizes the requested source subpath: relative, no dot segments, "." for the root.
    /// </summary>
    internal static string? NormalizeSourcePath(string? path)
    {
        if (path is null) return ".";
        var trimmed = path.Trim().Replace('\\', '/').Trim('/');
        if (trimmed.Length == 0 || trimmed == ".") return ".";
        if (trimmed.Length > MaximumSourcePathLength || !TextBounds.IsPersistable(trimmed)) return null;
        var segments = trimmed.Split('/');
        return segments.Any(segment => segment is "" or "." or ".." || segment.Any(char.IsControl))
            ? null : string.Join('/', segments);
    }

    internal static Result Copy(string workspaceRoot, Guid agentId, string sourcePath, string destinationRoot,
        CancellationToken cancellationToken)
    {
        WorkspaceFileSystem.DirectoryHandle agent;
        // An agent that never ran has no workspace yet: a refused import (400), not a server fault.
        try { agent = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaceRoot, [agentId.ToString("D")]); }
        catch (IOException exception)
        {
            throw new ImportException(WorkspaceFileSystem.IsSymbolicLinkRefusal(exception)
                ? "The agent workspace is a symbolic link; it cannot be imported."
                : "The agent's workspace does not exist yet (the agent has not run); there is nothing to import.");
        }
        using var _ = agent;
        var source = agent;
        var owned = new List<WorkspaceFileSystem.DirectoryHandle>();
        try
        {
            if (sourcePath != ".")
            {
                foreach (var segment in sourcePath.Split('/'))
                {
                    try { source = source.OpenExistingDirectory(segment); }
                    catch (IOException exception)
                    {
                        throw new ImportException(WorkspaceFileSystem.IsSymbolicLinkRefusal(exception)
                            ? $"The import source '{sourcePath}' passes through a symbolic link; choose the real directory."
                            : $"The import source '{sourcePath}' is not a directory in the agent workspace.");
                    }
                    owned.Add(source);
                }
            }
            using var destination = WorkspaceFileSystem.OpenExistingDirectoryChain(destinationRoot, []);
            var state = new CopyState(sourcePath == ".", cancellationToken);
            CopyDirectory(source, destination, 0, state);
            return new(state.Files, state.Directories, state.Links, state.Bytes, state.Special, state.Runtime, state.Repositories);
        }
        finally
        {
            foreach (var handle in owned) handle.Dispose();
        }
    }

    private sealed class CopyState(bool workspaceRoot, CancellationToken cancellationToken)
    {
        internal bool WorkspaceRoot { get; } = workspaceRoot;
        internal CancellationToken CancellationToken { get; } = cancellationToken;
        internal long Files, Directories, Links, Bytes, Special, Runtime, Repositories, Entries;
    }

    private static void CopyDirectory(WorkspaceFileSystem.DirectoryHandle source,
        WorkspaceFileSystem.DirectoryHandle destination, int depth, CopyState state, bool harnessRoot = false,
        IReadOnlySet<string>? reincluded = null)
    {
        if (depth > MaximumDepth)
            throw new ImportException($"The import source is nested deeper than {MaximumDepth} directories.");
        var names = source.EnumerateEntryNames().Order(StringComparer.Ordinal).ToArray();
        // A .gitignore applies to its directory and everything below it.
        if (Array.BinarySearch(names, ".gitignore", StringComparer.Ordinal) >= 0) reincluded = Reincluded(source, reincluded);
        foreach (var name in names)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (++state.Entries > MaximumEntries)
                throw new ImportException($"The import source has more than {MaximumEntries} entries. Import a subfolder, or remove build output and dependency folders from it first.");
            if (name == ".git")
            {
                state.Repositories++;
                continue;
            }
            if (depth == 0 && (RootRuntimeEntries.Contains(name, StringComparer.Ordinal)
                               || name.StartsWith(".playwright", StringComparison.Ordinal)
                               || state.WorkspaceRoot && WorkspaceRootAttachmentAreas.Contains(name, StringComparer.Ordinal))
                || harnessRoot && RootHarnessRuntimeEntries.Contains(name, StringComparer.Ordinal))
            {
                state.Runtime++;
                continue;
            }
            var info = source.Inspect(name);
            switch (info.Kind)
            {
                case WorkspaceFileSystem.EntryKind.Directory:
                    // Dependency and cache trees the repository's default excludes keep out of every commit are never
                    // part of the project: copying them only spent the bounds (and refused workspaces for them).
                    if (DefaultExcludedDirectories.Contains(name) && reincluded?.Contains(name) != true)
                    {
                        state.Runtime++;
                        break;
                    }
                    using (var child = source.OpenExistingDirectory(name))
                    using (var target = destination.EnsureDirectory(name, "import"))
                    {
                        state.Directories++;
                        CopyDirectory(child, target, depth + 1, state, harnessRoot: depth == 0 && name == ".harness", reincluded);
                    }
                    break;
                case WorkspaceFileSystem.EntryKind.RegularFile:
                    CopyFile(source, destination, name, info.Size, state);
                    break;
                case WorkspaceFileSystem.EntryKind.SymbolicLink:
                    destination.ReplaceSymbolicLink(name, source.ReadSymbolicLink(name)
                        ?? throw new ImportException($"Symbolic link '{name}' could not be read."));
                    state.Links++;
                    break;
                case WorkspaceFileSystem.EntryKind.Missing:
                    break; // Removed while copying; the copy is of what exists.
                default:
                    state.Special++;
                    break;
            }
        }
    }

    // The default excludes that name whole directories (GitEngine.DefaultExcludedPatterns: "node_modules/", ".venv/", …).
    private static readonly HashSet<string> DefaultExcludedDirectories = GitEngine.DefaultExcludedPatterns
        .Where(pattern => pattern.EndsWith('/')).Select(pattern => pattern[..^1]).ToHashSet(StringComparer.Ordinal);

    // A .gitignore outranks the default excludes: a "!" line naming one of those directories (vendored dependencies)
    // keeps it in the project, in the .gitignore's directory and below, so it is copied there. Returns the names
    // included again by this directory's file together with the inherited ones.
    private static IReadOnlySet<string>? Reincluded(WorkspaceFileSystem.DirectoryHandle directory, IReadOnlySet<string>? inherited)
    {
        if (directory.Inspect(".gitignore").Kind != WorkspaceFileSystem.EntryKind.RegularFile) return inherited;
        using var input = directory.OpenFileForRead(".gitignore");
        using var reader = new StreamReader(input);
        var buffer = new char[64 * 1024];
        var negations = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)).Split('\n').Where(line => line.StartsWith('!')).ToArray();
        var named = DefaultExcludedDirectories.Where(name => negations.Any(line => line.Contains(name, StringComparison.Ordinal))).ToArray();
        return named.Length == 0 ? inherited : new HashSet<string>(inherited is null ? named : named.Concat(inherited), StringComparer.Ordinal);
    }

    private static void CopyFile(WorkspaceFileSystem.DirectoryHandle source, WorkspaceFileSystem.DirectoryHandle destination,
        string name, long size, CopyState state)
    {
        if (size > MaximumBytes - state.Bytes)
            throw new ImportException($"The import source holds more than {MaximumBytes / (1024 * 1024 * 1024)} GiB. Import a subfolder, or remove build output and large data from it first.");
        using var input = source.OpenFileForRead(name);
        using var output = destination.CreateNewFile(name, 81_920);
        var buffer = new byte[81_920];
        long copied = 0;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            copied += read;
            if (copied > MaximumBytes - state.Bytes)
                throw new ImportException($"The import source holds more than {MaximumBytes / (1024 * 1024 * 1024)} GiB. Import a subfolder, or remove build output and large data from it first.");
            output.Write(buffer, 0, read);
        }
        output.Flush();
        WorkspaceFileSystem.DirectoryHandle.PreserveMode(input, output);
        state.Bytes += copied;
        state.Files++;
    }
}
