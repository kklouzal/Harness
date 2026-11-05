using System.Security.Cryptography;

/// <summary>
/// Prepares the exact per-owner directories and a generation's control leaves. Refuses to create anything
/// when the backing filesystem's marker is missing: an empty tree on the wrong disk would look like an
/// owner with no files. Component tokens are per generation and each leaf holds only its own.
/// </summary>
internal sealed class OwnerRuntimeFiles(OwnerRuntimeSettings settings)
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string ExecutionTemporaryDirectory = "tmp";
    internal static readonly TimeSpan NativeSessionRetention = TimeSpan.FromDays(30);
    internal const long NativeSessionBudgetBytes = 2L * 1024 * 1024 * 1024;
    // Relative to the owner's native home: each kind's sessions, rollouts and traces (Codex under CODEX_HOME, Claude under CLAUDE_CONFIG_DIR).
    private static readonly string[] NativeSessionDirectories =
    [
        "codex/sessions", "codex/archived_sessions", "codex/log", "codex/attachments", "codex/shell_snapshots",
        "claude/config/projects", "claude/config/sessions", "claude/config/todos", "claude/config/debug", "claude/config/shell-snapshots",
        "claude/config/file-history", "claude/config/session-env", "claude/config/paste-cache"
    ];
    // Prompt histories each CLI appends to and recreates. Named files, since their directories also hold credentials.
    private static readonly string[] NativeSessionFiles = ["codex/history.jsonl", "claude/config/history.jsonl"];

    internal void RequireBacking()
    {
        foreach (var root in new[] { settings.ServerWorkspaceRoot, settings.ServerNativeRoot })
            if (!File.Exists(Path.Combine(root, OwnerRuntimeSettings.BackingMarkerName)))
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                    "The execution environment's storage is not available.");
    }

    internal void PrepareOwner(Guid owner)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Owner runtimes are Linux Pods.");
        RequireBacking();
        var users = Path.Combine(settings.ServerWorkspaceRoot, WorkspaceSettings.UsersDirectory);
        if (!Directory.Exists(users))
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                "The execution environment's storage is not provisioned.");
        Directory.CreateDirectory(settings.ServerOwnerRoot(owner));
        RequirePlainDirectories(settings.ServerWorkspaceRoot, settings.ServerOwnerRoot(owner));
        PrepareNativeHome(owner);
    }

    /// <summary>The sign-in Pod mounts only the native home, so nothing about the owner's workspace is touched for it.</summary>
    internal void PrepareNativeHome(Guid owner)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Owner runtimes are Linux Pods.");
        RequireBacking();
        Directory.CreateDirectory(settings.ServerNativeHome(owner), OwnerOnly);
        RequirePlainDirectories(settings.ServerNativeRoot, settings.ServerNativeHome(owner));
    }

    internal void PrepareGeneration(Guid owner, Guid generation)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Owner runtimes are Linux Pods.");
        PrepareComponent(owner, generation, OwnerRuntimeSettings.ComponentExecution);
        Directory.CreateDirectory(Path.Combine(settings.ServerControlLeaf(owner, generation, OwnerRuntimeSettings.ComponentExecution), ExecutionTemporaryDirectory), OwnerOnly);
        PrepareComponent(owner, generation, OwnerRuntimeSettings.ComponentNative);
    }

    /// <summary>Its own leaf and token, in the same layout: a sign-in never shares a socket or token with a generation.</summary>
    internal void PrepareSignIn(Guid owner, Guid signIn) => PrepareComponent(owner, signIn, OwnerRuntimeSettings.ComponentNative);

    private void PrepareComponent(Guid owner, Guid generation, string component)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Owner runtimes are Linux Pods.");
        Directory.CreateDirectory(settings.ServerControlLeaf(owner, generation, component), OwnerOnly);
        RequirePlainDirectories(settings.ServerControlRoot, settings.ServerControlLeaf(owner, generation, component));
        using var stream = new FileStream(settings.ControlTokenPath(owner, generation, component), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        stream.Write(System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        stream.Flush(flushToDisk: true);
    }

    // Directory.CreateDirectory accepts a link to a directory, and so would the kubelet, which mounts whatever a hostPath reaches. This
    // server never makes one, so one here is refused before any Pod names the path. Only a check for this server's own mistakes: the
    // boundary against a compromised one is the initializer's and the native worker's own check of what they were given (spec 12.1).
    private static void RequirePlainDirectories(string root, string path)
    {
        for (var current = path; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
            if (new DirectoryInfo(current) is not { Exists: true, LinkTarget: null })
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StorageUnavailable,
                    "The execution environment's storage is not a plain directory.");
    }

    /// <summary>
    /// Removes an owner's whole native home: both kinds' accounts, sessions and journals. Refuses a missing backing store, so an
    /// unmounted disk cannot read as done, and a home replaced by a link. The caller proves nothing is running.
    /// </summary>
    internal void EraseNativeHome(Guid owner)
    {
        RequireBacking();
        var home = new DirectoryInfo(settings.ServerNativeHome(owner));
        if (!home.Exists && home.LinkTarget is null) return;
        if (home.LinkTarget is not null)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StorageUnavailable, "This account's native home is not a plain directory.");
        home.Delete(recursive: true);
    }

    /// <summary>
    /// Bounded retention of native session, rollout and trace files (spec 9.2.3): older than the window, or oldest first past the
    /// owner's budget. The caller holds the owner's start gate with the runtime proved stopped, so nothing is writing and no link
    /// can appear during the walk. Only these vendor directories are visited: credentials, configuration and Harness's own journals
    /// are elsewhere in the home. A continuation whose file went is revalidated or rebuilt from settled history (spec 13.6).
    /// </summary>
    internal int SweepNativeSessions(Guid owner, DateTimeOffset now)
    {
        if (!File.Exists(Path.Combine(settings.ServerNativeRoot, OwnerRuntimeSettings.BackingMarkerName))) return 0;
        var home = settings.ServerNativeHome(owner);
        var roots = NativeSessionDirectories.Select(relative => Path.Combine(home, relative)).Where(root => IsPlainDirectoryPath(home, root)).ToArray();
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var histories = NativeSessionFiles.Select(relative => new FileInfo(Path.Combine(home, relative)))
            .Where(file => file.Exists && file.LinkTarget is null && IsPlainDirectoryPath(home, file.DirectoryName!));
        var sessions = roots.SelectMany(root => new DirectoryInfo(root).EnumerateFiles("*", options)).Concat(histories).OrderBy(file => file.LastWriteTimeUtc).ToList();
        var total = sessions.Sum(file => file.Length);
        var removed = 0;
        foreach (var file in sessions)
        {
            if (now - file.LastWriteTimeUtc < NativeSessionRetention && total <= NativeSessionBudgetBytes) break;
            total -= file.Length;
            file.Delete();
            removed++;
        }
        if (removed > 0)
            foreach (var root in roots)
                foreach (var directory in new DirectoryInfo(root).EnumerateDirectories("*", options).OrderByDescending(item => item.FullName.Length))
                    if (!directory.EnumerateFileSystemInfos().Any()) directory.Delete();
        return removed;
    }

    // A worker with the home mounted could have planted a link anywhere on the way down.
    private static bool IsPlainDirectoryPath(string home, string path)
    {
        for (var current = path; ; current = Path.GetDirectoryName(current)!)
        {
            var directory = new DirectoryInfo(current);
            if (!directory.Exists || directory.LinkTarget is not null) return false;
            if (current == home) return true;
        }
    }

    /// <summary>Owners with a directory under the control root: everyone who ever ran a generation or a sign-in here since the node booted.</summary>
    internal IEnumerable<Guid> ControlLeafOwners() =>
        Directory.Exists(settings.ServerControlRoot)
            ? new DirectoryInfo(settings.ServerControlRoot).EnumerateDirectories().Select(item => Guid.TryParseExact(item.Name, "D", out var owner) ? owner : Guid.Empty)
                .Where(owner => owner != Guid.Empty).ToArray()
            : [];

    /// <summary>The generations and sign-ins this owner has control files for.</summary>
    internal IEnumerable<Guid> ControlLeafGenerations(Guid owner)
    {
        var directory = new DirectoryInfo(Path.Combine(settings.ServerControlRoot, owner.ToString("D")));
        return directory.Exists && directory.LinkTarget is null
            ? directory.EnumerateDirectories().Select(item => Guid.TryParseExact(item.Name, "D", out var generation) ? generation : Guid.Empty)
                .Where(generation => generation != Guid.Empty).ToArray()
            : [];
    }

    /// <summary>
    /// Removes this owner's control files for every generation outside <paramref name="live"/>: one whose end was proved but whose files
    /// could not go then, or a sign-in a restarted server cannot follow up. A token must not outlive the only process that had it. The caller
    /// holds what keeps any new leaf from appearing meanwhile.
    /// </summary>
    internal void RemoveStaleControlLeaves(Guid owner, IReadOnlySet<Guid> live)
    {
        foreach (var generation in ControlLeafGenerations(owner))
            if (!live.Contains(generation)) RetireGeneration(owner, generation);
    }

    /// <summary>Removes a settled generation's control files. Unresolved evidence lives in journals, not here.</summary>
    internal void RetireGeneration(Guid owner, Guid generation)
    {
        var path = Path.Combine(settings.ServerControlRoot, owner.ToString("D"), generation.ToString("D"));
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
