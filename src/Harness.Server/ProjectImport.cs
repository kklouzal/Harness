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
    internal const int MaximumPaths = 500;
    private const int MaximumSourcePathLength = 1024;

    // Runtime state of an agent workspace or worktree root (D3), skipped at the source root.
    private static readonly string[] RootRuntimeEntries = [".home", ".tmp", ".tools"];
    private static readonly string[] RootHarnessRuntimeEntries = ["exec-output", "exec-jobs", "mcp-output", "device-output", "inbox", "outbox"];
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

    /// <summary>
    /// Normalizes chosen files and folders (each as <see cref="NormalizeSourcePath"/>, the workspace itself excluded):
    /// ordered, without repeats and without what a chosen folder already contains. Null when one is not such a path or
    /// there are more than <see cref="MaximumPaths"/>.
    /// </summary>
    internal static IReadOnlyList<string>? NormalizeSourcePaths(IReadOnlyList<string?> paths)
    {
        if (paths.Count > MaximumPaths) return null;
        var normalized = paths.Select(path => path is null ? null : NormalizeSourcePath(path)).ToArray();
        if (normalized.Any(path => path is null or ".")) return null;
        var chosen = normalized.ToHashSet(StringComparer.Ordinal);
        return chosen.Where(path => !Parents(path!).Any(chosen.Contains)).Order(StringComparer.Ordinal).ToArray()!;

        static IEnumerable<string> Parents(string path)
        {
            for (var end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1)) yield return path[..end];
        }
    }

    /// <summary>Copies the directory <paramref name="sourcePath"/>, whose content becomes the destination's.</summary>
    internal static Result Copy(string workspaceRoot, Guid agentId, string sourcePath, string destinationRoot,
        CancellationToken cancellationToken) => Copy(workspaceRoot, agentId, destinationRoot, sourcePath == ".",
        (agent, destination, state) =>
    {
        var source = agent;
        var owned = new List<WorkspaceFileSystem.DirectoryHandle>();
        try
        {
            if (sourcePath != ".")
                foreach (var segment in sourcePath.Split('/'))
                {
                    state.Path.Add(segment);
                    owned.Add(source = OpenSourceDirectory(source, segment, sourcePath));
                }
            CopyDirectory(source, destination, 0, state);
        }
        finally
        {
            foreach (var handle in owned) handle.Dispose();
        }
    }, cancellationToken);

    /// <summary>
    /// Copies chosen files and folders (<see cref="NormalizeSourcePaths"/>) to the same relative paths, so relative paths
    /// that name them stay true. One that is not there fails the import; one inside what a copy skips is skipped too.
    /// </summary>
    internal static Result CopyPaths(string workspaceRoot, Guid agentId, IReadOnlyList<string> paths, string destinationRoot,
        CancellationToken cancellationToken) => Copy(workspaceRoot, agentId, destinationRoot, true,
        (agent, destination, state) =>
    {
        foreach (var path in paths)
        {
            var segments = path.Split('/');
            state.Path.Clear();
            state.Path.AddRange(segments);
            var (source, target, reincluded) = (agent, destination, Reincluded(agent, null));
            var owned = new List<WorkspaceFileSystem.DirectoryHandle>();
            try
            {
                var depth = 0;
                for (; depth < segments.Length - 1; depth++)
                {
                    var segment = segments[depth];
                    if (Skips(segment, depth, state, HarnessRoot()) || SkipsDirectory(segment, state, reincluded)) break;
                    owned.Add(source = OpenSourceDirectory(source, segment, path));
                    owned.Add(target = target.EnsureDirectory(segment, "import"));
                    reincluded = Reincluded(source, reincluded);
                }
                if (depth < segments.Length - 1) continue;
                if (source.Inspect(segments[^1]).Kind == WorkspaceFileSystem.EntryKind.Missing)
                    throw new ImportException($"'{path}' is no longer in the agent workspace. Choose the files again.");
                CopyEntry(source, target, segments[^1], depth, state, HarnessRoot(), reincluded);

                bool HarnessRoot() => depth == 1 && segments[0] == ".harness";
            }
            finally
            {
                foreach (var handle in owned) handle.Dispose();
            }
        }
    }, cancellationToken);

    /// <summary>Copies the directory <paramref name="name"/> as it is, runtime files included, within the same bounds.</summary>
    internal static void CopyTree(WorkspaceFileSystem.DirectoryHandle source, WorkspaceFileSystem.DirectoryHandle destination, string name,
        CancellationToken cancellationToken)
    {
        using var from = source.OpenExistingDirectory(name);
        using var to = destination.EnsureDirectory(name, "import");
        CopyDirectory(from, to, 1, new(false, cancellationToken));
    }

    /// <summary>Copies single files between two roots, to the same paths and within the same bounds.</summary>
    internal static void CopyFiles(string sourceRoot, string destinationRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var state = new CopyState(false, cancellationToken);
        foreach (var path in paths)
        {
            using var source = WorkspaceFileSystem.OpenParent(sourceRoot, path, createParents: false);
            using var destination = WorkspaceFileSystem.OpenParent(destinationRoot, path, createParents: true);
            CopyFile(source, destination, source.FileName, source.Inspect(source.FileName).Size, state);
        }
    }

    private static WorkspaceFileSystem.DirectoryHandle OpenSourceDirectory(WorkspaceFileSystem.DirectoryHandle parent,
        string segment, string sourcePath)
    {
        try { return parent.OpenExistingDirectory(segment); }
        catch (IOException exception)
        {
            throw new ImportException(WorkspaceFileSystem.IsSymbolicLinkRefusal(exception)
                ? $"The import source '{sourcePath}' passes through a symbolic link; choose the real directory."
                : $"The import source '{sourcePath}' is not a directory in the agent workspace.");
        }
    }

    private static Result Copy(string workspaceRoot, Guid agentId, string destinationRoot, bool fromWorkspaceRoot,
        Action<WorkspaceFileSystem.DirectoryHandle, WorkspaceFileSystem.DirectoryHandle, CopyState> copy, CancellationToken cancellationToken)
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
        using var destination = WorkspaceFileSystem.OpenExistingDirectoryChain(destinationRoot, []);
        var state = new CopyState(fromWorkspaceRoot, cancellationToken);
        try { copy(agent, destination, state); }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException io && WorkspaceFileSystem.IsPermissionDenied(io))
        {
            throw new ImportException($"'{string.Join('/', state.Path)}' could not be copied: permission denied. Make it readable in the agent workspace, or leave it out.");
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsOutOfSpace(exception))
        {
            throw new ImportException("There is not enough disk space for the project's copy of the files.");
        }
        return new(state.Files, state.Directories, state.Links, state.Bytes, state.Special, state.Runtime, state.Repositories);
    }

    /// <summary>
    /// Whether the workspace root's entry <paramref name="name"/> is never project content: Harness's runtime state, a
    /// repository, or a dependency or cache tree the default excludes name.
    /// </summary>
    internal static bool IsRuntimeRootEntry(string name) => name is ".git" or ".harness" || IsRuntimeEntry(name, workspaceRoot: true)
        || DefaultExcludedDirectories.Contains(name);

    private static bool IsRuntimeEntry(string name, bool workspaceRoot) => RootRuntimeEntries.Contains(name, StringComparer.Ordinal)
        || name.StartsWith(".playwright", StringComparison.Ordinal)
        || workspaceRoot && WorkspaceRootAttachmentAreas.Contains(name, StringComparer.Ordinal);

    private sealed class CopyState(bool workspaceRoot, CancellationToken cancellationToken)
    {
        internal bool WorkspaceRoot { get; } = workspaceRoot;
        internal CancellationToken CancellationToken { get; } = cancellationToken;
        // The entry being copied, from the source's root; after a failure, the one that failed.
        internal List<string> Path { get; } = [];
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
            state.Path.Add(name);
            CopyEntry(source, destination, name, depth, state, harnessRoot, reincluded);
            state.Path.RemoveAt(state.Path.Count - 1);
        }
    }

    private static void CopyEntry(WorkspaceFileSystem.DirectoryHandle source, WorkspaceFileSystem.DirectoryHandle destination,
        string name, int depth, CopyState state, bool harnessRoot, IReadOnlySet<string>? reincluded)
    {
        state.CancellationToken.ThrowIfCancellationRequested();
        if (++state.Entries > MaximumEntries)
            throw new ImportException($"The import source has more than {MaximumEntries} entries. Import a subfolder, or remove build output and dependency folders from it first.");
        if (Skips(name, depth, state, harnessRoot)) return;
        var info = source.Inspect(name);
        switch (info.Kind)
        {
            case WorkspaceFileSystem.EntryKind.Directory:
                if (SkipsDirectory(name, state, reincluded)) break;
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

    // Whether the entry, of any kind, is no project content; counted as such.
    private static bool Skips(string name, int depth, CopyState state, bool harnessRoot)
    {
        if (name == ".git")
        {
            state.Repositories++;
            return true;
        }
        if ((depth != 0 || !IsRuntimeEntry(name, state.WorkspaceRoot))
            && !(harnessRoot && RootHarnessRuntimeEntries.Contains(name, StringComparer.Ordinal))) return false;
        state.Runtime++;
        return true;
    }

    // Dependency and cache trees the repository's default excludes keep out of every commit are never part of the
    // project: copying them only spent the bounds (and refused workspaces for them).
    private static bool SkipsDirectory(string name, CopyState state, IReadOnlySet<string>? reincluded)
    {
        if (!DefaultExcludedDirectories.Contains(name) || reincluded?.Contains(name) == true) return false;
        state.Runtime++;
        return true;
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
