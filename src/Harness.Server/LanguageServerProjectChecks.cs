// The execution sidecar and its project caches are Linux-only; Unix modes are part of their handling.
#pragma warning disable CA1416
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// A coding worktree as project checks see it: the worktree (read-only and executable for the
/// check), the repository (read-only), and the project directory whose
/// <c>caches/project-checks/&lt;conversation&gt;/</c> holds each check's persistent scratch directory.
/// </summary>
internal sealed record ProjectCheckRoot(string Worktree, string Repository, string ProjectDirectory, Guid ConversationId)
{
    internal string ScratchParent => Path.Combine(ProjectDirectory, ExecutionRootLayout.CachesDirectory, LanguageProjectCheckRunner.CacheDirectory);
}

/// <summary>
/// Execution-sidecar project checks (docs/language-packs.md#project-checks). Checks run only when
/// the server asks (<c>/v1/language/project-check</c>): one at a time across the sidecar, at low CPU
/// priority (<c>nice -n 10</c>), through the trusted launcher under a policy that makes the worktree
/// and repository read-only and only the check's own scratch directory writable. The scratch
/// directory (HOME, TMPDIR, XDG caches and the pack's build caches such as CARGO_TARGET_DIR or
/// GOCACHE through <c>${scratch}</c>) persists between runs so repeated checks are incremental; it
/// lives under the project's caches, outside the worktree, and is bounded by size and age and
/// removed once its worktree is gone. Commands get no network: the sandbox denies TCP bind and
/// connect (Landlock ABI 4, Linux 6.7+; older kernels have only the following configuration),
/// proxy variables point at a closed port and the package managers are switched offline. UDP is
/// not covered by Landlock. Output is captured up to a byte bound and
/// parsed by the check's declared parser; findings are bounded per check.
/// </summary>
internal sealed partial class LanguageProjectCheckRunner(LanguageServerManager manager)
{
    internal const string CacheDirectory = "project-checks";
    internal const string Ok = "ok";
    internal const string Timeout = "timeout";
    internal const string Failed = "failed";
    internal const string Unavailable = "unavailable";
    internal const string Skipped = "skipped";
    internal const string NiceExecutable = "/usr/bin/nice";
    internal const int NiceLevel = 10;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(200);

    // Directories never enumerated for a full "files" run: version control, Harness runtime state
    // and dependency trees. Hidden directories are skipped as well.
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.Ordinal)
    {
        "node_modules", "__pycache__", "target", "vendor"
    };

    // Applied to every check process after the pack's own variables: no network, no user config.
    private static readonly KeyValuePair<string, string>[] OfflineEnvironment =
    [
        new("HTTP_PROXY", "http://127.0.0.1:9"), new("HTTPS_PROXY", "http://127.0.0.1:9"), new("ALL_PROXY", "http://127.0.0.1:9"),
        new("http_proxy", "http://127.0.0.1:9"), new("https_proxy", "http://127.0.0.1:9"), new("all_proxy", "http://127.0.0.1:9"),
        new("NO_PROXY", ""), new("no_proxy", ""),
        new("CARGO_NET_OFFLINE", "true"), new("GOPROXY", "off"), new("GOTOOLCHAIN", "local"),
        new("npm_config_offline", "true"), new("PIP_NO_INDEX", "1"), new("UV_OFFLINE", "1")
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private LanguageRuntimeOptions Options => manager.Options;

    /// <summary>
    /// Runs the project checks of the given packs (every published pack with checks when null) in
    /// pack-id order within <paramref name="budget"/>. <paramref name="changedPaths"/> scopes the run:
    /// checks no changed path is relevant to are skipped and "files" checks analyse only the changed
    /// files; null runs every applicable check over the whole root.
    /// </summary>
    internal async Task<ProjectCheckReply> RunAsync(ProjectCheckRoot root, IReadOnlyList<string>? packIds,
        IReadOnlyCollection<string>? changedPaths, TimeSpan budget, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + budget;
        var packs = ResolvePacks(packIds);
        var results = new List<ProjectCheckResult>();
        try { PruneScratch(root); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Pruning bounds the caches; a failed pass leaves them for the next request and never blocks the checks.
            manager.Logger?.LogWarning(exception, "Project-check cache pruning failed for {Project}", root.ProjectDirectory);
        }
        foreach (var (id, pack, problem) in packs)
        {
            if (pack is null)
            {
                results.Add(ProjectCheckResult.Without(id, "", null, Unavailable, problem));
                continue;
            }
            foreach (var check in pack.Manifest.ProjectChecks)
                results.Add(await RunCheckAsync(root, pack, check, changedPaths, deadline, cancellationToken));
        }
        return new ProjectCheckReply(LanguagePackProjectChecks.FitReply(results, LanguagePackProjectChecks.MaximumReplyBytes));
    }

    private List<(string Id, InstalledLanguagePack? Pack, string? Problem)> ResolvePacks(IReadOnlyList<string>? packIds)
    {
        IReadOnlyList<LanguagePackIndexEntry> index;
        try { index = new LanguagePackFiles(Options.ToolsRoot).ReadIndex(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException
                                          or UnauthorizedAccessException)
        {
            throw new LanguageOperationException(LanguageStatus.Unavailable, "The language-pack index could not be read: " + exception.Message);
        }
        var ids = packIds ?? index.Select(entry => entry.Id).Order(StringComparer.Ordinal).ToArray();
        var resolved = new List<(string, InstalledLanguagePack?, string?)>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var entry = index.FirstOrDefault(item => item.Id == id);
            if (entry is null)
            {
                if (packIds is not null) resolved.Add((id, null, $"Language pack {id} is not installed in the execution runtime."));
                continue;
            }
            try
            {
                var pack = manager.ResolvePack(entry.Id, entry.Version);
                if (pack.Manifest.ProjectChecks.Count > 0 || packIds is not null) resolved.Add((id, pack, null));
            }
            catch (LanguageOperationException exception) { resolved.Add((id, null, exception.Message)); }
        }
        return resolved;
    }

    private async Task<ProjectCheckResult> RunCheckAsync(ProjectCheckRoot root, InstalledLanguagePack pack,
        LanguagePackProjectCheck check, IReadOnlyCollection<string>? changedPaths, DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        var scope = check.Scope == LanguagePackCheckScope.Files ? "files" : "project";
        ProjectCheckResult Outcome(string status, string message, IReadOnlyList<string>? scoped = null) =>
            ProjectCheckResult.Without(pack.Id, check.Id, pack.Version, status, message) with { Scope = scope, ScopedPaths = scoped };

        foreach (var requirement in pack.Manifest.Requires)
            if (!File.Exists(requirement.Path))
                return Outcome(Unavailable, $"Language pack {pack.Id} requires {requirement.Name} at {requirement.Path}, which this execution image does not provide.");
        var rootNames = RootEntryNames(root.Worktree);
        if (check.WhenFiles.Count > 0 && !HasMarker(rootNames, check.WhenFiles))
            return Outcome(Skipped, $"No {string.Join(" or ", check.WhenFiles)} at the root of the worktree.");
        LanguagePackCompileDatabase? database = null;
        if (check.CompileDatabase)
        {
            try { database = LanguagePackCompileDatabase.Read(root.Worktree); }
            catch (InvalidDataException exception) { return Outcome(Failed, TextBounds.BoundDiagnostic(exception.Message, 1_000)); }
            if (database is null) return Outcome(Skipped, $"No {LanguagePackCompileDatabase.FileName} at the root of the worktree.");
        }
        using var databaseScope = database;

        IReadOnlyList<string>? scopedPaths = null;
        IReadOnlyList<string>? files = null;
        if (changedPaths is not null)
        {
            var relevant = changedPaths.Where(path => IsRelevant(pack, check, Path.GetFileName(path))).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            if (relevant.Length == 0) return Outcome(Skipped, "No changed file is relevant to this check.");
            // A changed marker or configuration file, or a file of the pack the check does not take
            // itself (a header for clang-tidy), can change the findings of any file: re-check every file.
            if (check.Scope == LanguagePackCheckScope.Files && relevant.All(path => IsCheckedFile(check, Path.GetFileName(path))))
            {
                scopedPaths = relevant;
                // A compile-database check can analyse only files with a compile command.
                files = scopedPaths.Where(path => IsRegularFile(root.Worktree, path) && database?.Lists(path) != false).ToArray();
                if (files.Count == 0)
                    return ProjectCheckResult.Without(pack.Id, check.Id, pack.Version, Ok, null) with
                    {
                        Scope = scope,
                        ScopedPaths = scopedPaths,
                        AnalyzedFiles = 0
                    };
            }
        }
        var missing = check.RequiresPaths.FirstOrDefault(path => !Path.Exists(Path.Combine(root.Worktree, path)));
        if (missing is not null)
            return Outcome(Unavailable, $"{missing} does not exist in the worktree; install the project's dependencies first.", scopedPaths);

        var truncatedFiles = false;
        if (check.Scope == LanguagePackCheckScope.Files && files is null)
        {
            (files, truncatedFiles) = AllFiles(root, pack, check, database);
            if (files.Count == 0) return NoFiles(pack, check, database) with { Scope = scope };
        }

        // The command line is bounded (LanguageProcess.MaximumCommandBytes). Changed files that do not
        // fit become a whole-root run, whose result replaces every stored item; a whole-root run checks
        // the files that fit, in path order, and is marked truncated like the file-count bound.
        var scratch = ScratchDirectory(root, pack, check);
        var template = CommandTemplate(root, pack, check, scratch, rootNames, scoped: scopedPaths is not null);
        if (files is not null)
        {
            var fitting = FittingFiles(template, files);
            if (fitting < files.Count && scopedPaths is not null)
            {
                scopedPaths = null;
                (files, truncatedFiles) = AllFiles(root, pack, check, database);
                if (files.Count == 0) return NoFiles(pack, check, database) with { Scope = scope };
                template = CommandTemplate(root, pack, check, scratch, rootNames, scoped: false);
                fitting = FittingFiles(template, files);
            }
            if (fitting == 0)
                return Outcome(Failed, $"{check.Name}'s command line does not fit {LanguageProcess.MaximumCommandBytes >> 20} MiB even with one file.");
            if (fitting < files.Count)
            {
                files = files.Take(fitting).ToArray();
                truncatedFiles = true;
            }
        }

        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return Outcome(Timeout, "The request's time budget ended before this check could start.", scopedPaths);
        if (!_gate.Wait(0) && !await _gate.WaitAsync(remaining, cancellationToken))
            return Outcome(Timeout, "Another project check held the runtime for the whole time budget; this check did not start.", scopedPaths);
        try
        {
            remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return Outcome(Timeout, "The request's time budget ended before this check could start.", scopedPaths);
            var timeout = TimeSpan.FromSeconds(check.TimeoutSeconds);
            if (remaining < timeout) timeout = remaining;
            // A compile-database check runs once per entry directory (its output's relative paths are
            // relative to it); every other check runs once. The runs share the check's time limit.
            IReadOnlyList<(string? Directory, IReadOnlyList<string>? Files)> plan = database is null
                ? [(null, files)]
                : database.Runs(files!).Select(run => ((string?)run.Directory, (IReadOnlyList<string>?)run.Files)).ToArray();
            var runs = new List<Run>();
            try
            {
                PrepareScratch(root, pack, check);
                var stop = DateTimeOffset.UtcNow + timeout;
                foreach (var (directory, runFiles) in plan)
                {
                    var left = stop - DateTimeOffset.UtcNow;
                    if (left <= TimeSpan.Zero)
                    {
                        runs.Add(new Run(-1, [], true, null, true, "", TimedOut: true, null, 0, null, null, null));
                        break;
                    }
                    if (database is not null) WriteCompileDatabase(root, pack, check, database, directory!, runFiles!);
                    var argv = template.SelectMany(argument => argument is null ? runFiles!.Select(file => "./" + file) : [argument]).ToArray();
                    var run = await ExecuteAsync(root, pack, check, argv, scratch, left, cancellationToken) with { Base = directory };
                    runs.Add(run);
                    if (run.TimedOut || run.Killed is not null) break;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
                                              or System.ComponentModel.Win32Exception or LanguageOperationException)
            {
                // This check could not start (its scratch, the launcher or the process start failed): it alone
                // reports failed; the request's other checks still run.
                manager.Logger?.LogWarning(exception, "Project check {Pack}/{Check} could not run", pack.Id, check.Id);
                return Outcome(Failed, TextBounds.BoundDiagnostic($"{check.Name} could not run: {exception.Message}", 1_000), scopedPaths);
            }
            var result = Interpret(root, pack, check, runs, scopedPaths, files?.Count, truncatedFiles) with { Scope = scope };
            if (database?.Note is { } refused) result = result with { Message = result.Message is null ? refused : result.Message + " " + refused };
            string? note;
            try { note = EnforceScratchBound(root, pack, check); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                manager.Logger?.LogWarning(exception, "Project-check cache bound could not be enforced for {Pack}/{Check}", pack.Id, check.Id);
                note = TextBounds.BoundDiagnostic($"Its cache could not be measured or cleared: {exception.Message}", 300);
            }
            return note is null ? result : result with { Message = result.Message is null ? note : result.Message + " " + note };
        }
        finally
        {
            _gate.Release();
        }
    }

    // The check's command line with null where ${files} expands (nice, the command, default arguments
    // without a configuration file, then the scoped or whole-root arguments).
    private static List<string?> CommandTemplate(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check,
        string scratch, string[] rootNames, bool scoped)
    {
        var argv = new List<string?> { NiceExecutable, "-n", NiceLevel.ToString(System.Globalization.CultureInfo.InvariantCulture),
            pack.Manifest.Expand(check.Command, pack.Directory, root.Worktree, scratch: scratch) };
        if (!HasMarker(rootNames, check.ConfigFiles))
            argv.AddRange(check.DefaultArgs.Select(argument => pack.Manifest.Expand(argument, pack.Directory, root.Worktree, scratch: scratch)));
        foreach (var argument in scoped ? check.FileArgs ?? check.Args : check.Args)
            argv.Add(argument == LanguagePackManifest.FilesPlaceholder ? null
                : pack.Manifest.Expand(argument, pack.Directory, root.Worktree, scratch: scratch));
        return argv;
    }

    // Every file a full "files" run analyses: the worktree walk, or a compile database's listed files
    // that the walk would take (the same patterns, skipped directories and no links).
    private (IReadOnlyList<string> Files, bool Truncated) AllFiles(ProjectCheckRoot root, InstalledLanguagePack pack,
        LanguagePackProjectCheck check, LanguagePackCompileDatabase? database)
    {
        if (database is null) return EnumerateFiles(root.Worktree, pack, check, Options.MaximumProjectCheckFiles);
        var ignored = IgnoredDirectories(pack);
        return database.Files(path =>
        {
            var segments = path.Split('/');
            return segments.Length <= 33 && check.MatchesFile(segments[^1])
                   && segments[..^1].All(segment => !segment.StartsWith('.') && !ignored.Contains(segment))
                   && IsRegularFile(root.Worktree, path);
        }, Options.MaximumProjectCheckFiles);
    }

    private static ProjectCheckResult NoFiles(InstalledLanguagePack pack, LanguagePackProjectCheck check, LanguagePackCompileDatabase? database)
    {
        var message = database is null
            ? "No file of this check exists in the worktree."
            : $"{LanguagePackCompileDatabase.FileName} lists no file of this check in the worktree."
              + (database.Note is { } note ? " " + note : "");
        return ProjectCheckResult.Without(pack.Id, check.Id, pack.Version, Ok, message) with { AnalyzedFiles = 0 };
    }

    // The run's database, written fresh on owned descriptors (links refused) beneath the check directory.
    private static void WriteCompileDatabase(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check,
        LanguagePackCompileDatabase database, string directory, IReadOnlyList<string> files)
    {
        DeleteTree(Path.Combine(ScratchDirectory(root, pack, check), LanguagePackCompileDatabase.ScratchDirectory));
        using var owner = WorkspaceFileSystem.OpenExistingDirectoryChain(root.ProjectDirectory,
            [ExecutionRootLayout.CachesDirectory, CacheDirectory, root.ConversationId.ToString("D"), ScratchName(pack, check)]);
        using var target = owner.EnsureDirectory(LanguagePackCompileDatabase.ScratchDirectory, "project-check compile database");
        using var stream = target.CreateNewFile(LanguagePackCompileDatabase.FileName);
        database.Write(stream, root.Worktree, directory, files);
    }

    /// <summary>How many of <paramref name="files"/> (in order) fit the command-line bound with the template's other arguments.</summary>
    internal static int FittingFiles(IReadOnlyList<string?> template, IReadOnlyList<string> files)
    {
        var slots = template.Count(argument => argument is null);
        if (slots == 0) return files.Count;
        var room = LanguageProcess.MaximumCommandBytes - LanguageProcess.CommandBytes(template.OfType<string>());
        var count = 0;
        foreach (var file in files)
        {
            room -= (long)slots * LanguageProcess.ArgumentBytes("./" + file);
            if (room < 0) break;
            count++;
        }
        return count;
    }

    // A changed path concerns a check when it is one of the check's files or its pack's, or one of
    // its marker or configuration files.
    private static bool IsRelevant(InstalledLanguagePack pack, LanguagePackProjectCheck check, string name) =>
        check.MatchesFile(name) || pack.Manifest.Files.Any(pattern => pattern.Matches(name))
        || HasMarker([name], check.WhenFiles) || HasMarker([name], check.ConfigFiles);

    private static bool IsCheckedFile(LanguagePackProjectCheck check, string name) =>
        check.MatchesFile(name) && !HasMarker([name], check.WhenFiles) && !HasMarker([name], check.ConfigFiles);

    private static bool IsRegularFile(string root, string path)
    {
        try
        {
            var info = new FileInfo(Path.Combine(root, path));
            return info.Exists && info.LinkTarget is null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool MarkerMatches(string marker, string name) =>
        Regex.IsMatch(name, "^" + string.Join(".*", marker.Split('*').Select(Regex.Escape)) + "$", RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

    /// <summary>The names at the root (at most 10,000) that marker files are looked up in; empty when the root cannot be read.</summary>
    internal static string[] RootEntryNames(string root)
    {
        try { return Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).OfType<string>().Take(10_000).ToArray(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static bool HasMarker(IEnumerable<string> names, IReadOnlyList<string> markers) =>
        names.Any(name => markers.Any(marker => MarkerMatches(marker, name)));

    /// <summary>
    /// Every file of the worktree a "files" check analyses in a full run, in path order: matching
    /// file names, without following links, outside hidden directories, dependency trees and the
    /// pack's ignored directories. Bounded by count; the second value says the bound cut the list.
    /// </summary>
    internal static (IReadOnlyList<string> Files, bool Truncated) EnumerateFiles(string root, InstalledLanguagePack pack,
        LanguagePackProjectCheck check, int maximum)
    {
        var ignored = IgnoredDirectories(pack);
        var found = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false
        };
        var pending = new Stack<(string Directory, string Relative, int Depth)>();
        pending.Push((root, "", 0));
        var visited = 0;
        while (pending.Count > 0)
        {
            var (directory, relative, depth) = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory, "*", options).Order(StringComparer.Ordinal).ToArray(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            var subdirectories = new List<(string, string, int)>();
            foreach (var entry in entries)
            {
                if (++visited > 200_000) return (found, true);
                var name = Path.GetFileName(entry);
                var path = relative.Length == 0 ? name : relative + "/" + name;
                if (Directory.Exists(entry))
                {
                    if (depth < 32 && !name.StartsWith('.') && !ignored.Contains(name)) subdirectories.Add((entry, path, depth + 1));
                }
                else if (check.MatchesFile(name) && LanguagePackManifest.IsSafeRelativePath(path, ProjectCheckItem.MaximumPathCharacters))
                {
                    if (found.Count >= maximum) return (found, true);
                    found.Add(path);
                }
            }
            for (var index = subdirectories.Count - 1; index >= 0; index--) pending.Push(subdirectories[index]);
        }
        found.Sort(StringComparer.Ordinal);
        return (found, false);
    }

    // Directory names a full "files" run never enters: dependency trees and the pack's single-name ignores.
    private static HashSet<string> IgnoredDirectories(InstalledLanguagePack pack)
    {
        var ignored = new HashSet<string>(SkippedDirectories, StringComparer.Ordinal);
        foreach (var pattern in pack.Manifest.DefaultIgnores)
            if (pattern.EndsWith('/') && pattern.IndexOfAny(['/', '*', '?', '['], 0, pattern.Length - 1) < 0)
                ignored.Add(pattern[..^1]);
        return ignored;
    }

    // Base: the root-relative directory the run's relative output paths are relative to (a
    // compile-database entry directory), null for the root.
    private sealed record Run(int ExitCode, byte[] Output, bool OutputComplete, byte[]? Errors, bool ErrorsComplete, string StderrTail, bool TimedOut,
        string? Killed, long DurationMilliseconds, long? CpuMilliseconds, long? PeakResidentBytes, string? CleanupFailure,
        string? Base = null);

    private async Task<Run> ExecuteAsync(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check,
        IReadOnlyList<string> argv, string scratch, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var policy = new ExecSandboxPolicy(
            [
                new ExecSandboxRule(root.Worktree, ExecSandboxAccess.ReadExecute),
                new ExecSandboxRule(root.Repository, ExecSandboxAccess.ReadOnly),
                new ExecSandboxRule(scratch, ExecSandboxAccess.ReadWrite)
            ], [], DenyNetwork: true);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = Path.Combine(scratch, "home"),
            ["TMPDIR"] = Path.Combine(scratch, "tmp"),
            ["TMUX_TMPDIR"] = Path.Combine(scratch, "tmp"),
            ["XDG_CACHE_HOME"] = Path.Combine(scratch, "cache"),
            ["XDG_CONFIG_HOME"] = Path.Combine(scratch, "config"),
            ["XDG_DATA_HOME"] = Path.Combine(scratch, "data"),
            ["XDG_STATE_HOME"] = Path.Combine(scratch, "state")
        };
        foreach (var (name, value) in check.Environment)
            overrides[name] = pack.Manifest.Expand(value, pack.Directory, root.Worktree, scratch: scratch);
        foreach (var (name, value) in OfflineEnvironment) overrides[name] = value;
        var stopwatch = Stopwatch.StartNew();
        using var process = LanguageProcess.Start(new LanguageRoot("check:" + root.Worktree, root.Worktree, policy), pack, argv,
            new Dictionary<string, string>(), Options.UseTrustedLauncher, overrides);
        process.StandardInput.Close();
        var parseErrors = LanguagePackCheckOutputs.ReadsStandardError(check.Output);
        var stdout = new PrefixCapture(Options.MaximumProjectCheckOutputBytes);
        var stderr = new PrefixCapture(parseErrors ? Options.MaximumProjectCheckOutputBytes : 0, tail: 4_096);
        var drains = Task.WhenAll(stdout.DrainAsync(process.StandardOutput.BaseStream), stderr.DrainAsync(process.StandardError.BaseStream));
        long? peak = null;
        long? cpu = null;
        string? killed = null;
        string? cleanup = null;
        var timedOut = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var exited = process.WaitForExitAsync(deadline.Token);
            while (!exited.IsCompleted)
            {
                await Task.WhenAny(exited, Task.Delay(SampleInterval, CancellationToken.None));
                if (exited.IsCompleted) break;
                if (LanguageProcess.TreeResidentBytes(process.Id) is { } resident)
                {
                    peak = Math.Max(peak ?? 0, resident);
                    if (resident > Options.MaximumProjectCheckResidentBytes)
                    {
                        killed = $"{check.Name} used {resident >> 20} MiB, above the {Options.MaximumProjectCheckResidentBytes >> 20} MiB project-check memory bound, and was stopped.";
                        cleanup = await LanguageProcess.StopAsync(process, Options.UseTrustedLauncher);
                        break;
                    }
                }
                if (TreeCpuMilliseconds(process.Id) is { } used) cpu = Math.Max(cpu ?? 0, used);
            }
            await exited;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            cleanup = await LanguageProcess.StopAsync(process, Options.UseTrustedLauncher);
        }
        catch (Exception failure)
        {
            if (await LanguageProcess.StopAsync(process, Options.UseTrustedLauncher) is { } unconfirmed)
                throw LanguageProcess.WithCleanupFailure(failure, unconfirmed);
            throw;
        }
        try { await drains.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None); }
        catch (TimeoutException) { /* A descendant kept a pipe open after the check ended; what was read stands. */ }
        stopwatch.Stop();
        return new Run(timedOut || killed is not null ? -1 : process.ExitCode, stdout.ToArray(), !stdout.Overflowed,
            parseErrors ? stderr.ToArray() : null, !stderr.Overflowed, stderr.Tail,
            timedOut, killed, stopwatch.ElapsedMilliseconds, cpu, peak, cleanup);
    }

    // The runs of one check (one, or one per compile-database directory; only the last can have
    // timed out or been stopped): each run's exit status must be explained by its own findings.
    private ProjectCheckResult Interpret(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check, IReadOnlyList<Run> runs,
        IReadOnlyList<string>? scopedPaths, int? fileCount, bool truncatedFiles)
    {
        var baseline = ProjectCheckResult.Without(pack.Id, check.Id, pack.Version, Ok, null) with
        {
            DurationMs = runs.Sum(run => run.DurationMilliseconds),
            CpuMs = runs.Any(run => run.CpuMilliseconds is not null) ? runs.Sum(run => run.CpuMilliseconds ?? 0) : null,
            PeakRssBytes = runs.Max(run => run.PeakResidentBytes),
            ScopedPaths = scopedPaths,
            AnalyzedFiles = fileCount
        };
        var last = runs[^1];
        // A stopped run's capture is read as a prefix (its findings printed before the stop are listed).
        LanguagePackCheckOutputs.Parsed Parse(Run run) => LanguagePackCheckOutputs.Parse(check.Output, run.Output,
            run.OutputComplete && !run.TimedOut, root.Worktree, check.Id, run.Errors, run.ErrorsComplete && !run.TimedOut, run.Base);
        if (last.TimedOut)
        {
            // Findings printed before the stop are still reported (a long clang-tidy or cargo run
            // streams them), marked truncated: the run did not cover everything.
            var partial = Merge(runs.Select(Parse).ToArray());
            return baseline with
            {
                Status = Timeout,
                Message = $"{check.Name} exceeded its time limit and was stopped"
                          + (partial.Items.Count > 0 ? $"; {partial.Items.Count} findings printed before the stop are listed." : ".")
                          + (last.CleanupFailure is null ? "" : $" The stop is unconfirmed: {last.CleanupFailure}."),
                Totals = ProjectCheckTotals.Of(partial.Items),
                Items = Ordered(partial.Items).Take(Options.MaximumProjectCheckItems).ToArray(),
                Truncated = true
            };
        }
        if (last.Killed is not null)
            return baseline with
            {
                Status = Failed,
                Message = last.CleanupFailure is null ? last.Killed : $"{last.Killed} The stop is unconfirmed: {last.CleanupFailure}."
            };
        var parsedRuns = runs.Select(run => (Run: run, Parsed: Parse(run))).ToArray();
        var parsed = Merge(parsedRuns.Select(pair => pair.Parsed).ToArray());
        var complete = runs.All(run => run.OutputComplete && run.ErrorsComplete);
        foreach (var (run, own) in parsedRuns)
        {
            var explained = run.ExitCode == 0
                            || LanguagePackCheckOutputs.FindingsExitCodes(check.Output).Contains(run.ExitCode) && own.Items.Count + own.OutsideRoot > 0;
            if (!explained || own.Malformed && run.OutputComplete && run.ErrorsComplete)
                return baseline with
                {
                    Status = Failed,
                    Message = TextBounds.BoundDiagnostic(
                        (own.Malformed ? $"{check.Name} output could not be read as {check.Output}" : $"{check.Name} exited with {run.ExitCode}")
                        + (run.StderrTail.Trim().Length > 0 ? ": " + run.StderrTail.Trim() : "."), 1_000)
                };
        }
        var ordered = Ordered(parsed.Items);
        var notes = new List<string>();
        if (!complete) notes.Add($"Output beyond {Options.MaximumProjectCheckOutputBytes >> 20} MiB was not read.");
        if (truncatedFiles)
            notes.Add($"Only the first {fileCount} files (in path order) were checked: a run takes at most {Options.MaximumProjectCheckFiles} files "
                      + $"and {LanguageProcess.MaximumCommandBytes >> 20} MiB of command line.");
        if (parsed.OutsideRoot > 0) notes.Add($"{parsed.OutsideRoot} findings outside the worktree were omitted.");
        return baseline with
        {
            Totals = ProjectCheckTotals.Of(parsed.Items),
            Items = ordered.Take(Options.MaximumProjectCheckItems).ToArray(),
            Truncated = ordered.Length > Options.MaximumProjectCheckItems || !complete || truncatedFiles,
            AnalyzedFiles = parsed.AnalysedFiles ?? fileCount,
            Message = notes.Count == 0 ? null : string.Join(" ", notes)
        };
    }

    // Findings of several runs (a header's finding repeats in every run that includes it: kept once).
    private static LanguagePackCheckOutputs.Parsed Merge(IReadOnlyList<LanguagePackCheckOutputs.Parsed> parts) =>
        parts.Count == 1 ? parts[0] : new LanguagePackCheckOutputs.Parsed(
            parts.SelectMany(part => part.Items).Distinct().ToArray(), parts.Sum(part => part.OutsideRoot),
            parts.Any(part => part.AnalysedFiles is null) ? null : parts.Sum(part => part.AnalysedFiles),
            parts.Any(part => part.Malformed));

    private static ProjectCheckItem[] Ordered(IEnumerable<ProjectCheckItem> items) => items
        .OrderBy(item => ProjectCheckItem.SeverityRank(item.Severity) ?? 3).ThenBy(item => item.Path, StringComparer.Ordinal)
        .ThenBy(item => item.Line).ThenBy(item => item.Column).ToArray();

    // ---- Scratch directories: <project>/caches/project-checks/<conversation>/<pack>.<check>/ ----

    private static string ScratchName(InstalledLanguagePack pack, LanguagePackProjectCheck check) => $"{pack.Id}.{check.Id}";

    private static string ScratchDirectory(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check) =>
        Path.Combine(root.ScratchParent, root.ConversationId.ToString("D"), ScratchName(pack, check));

    private static void PrepareScratch(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check)
    {
        var conversation = root.ConversationId.ToString("D");
        var name = ScratchName(pack, check);
        // Created on owned descriptors with links refused; only the sidecar writes above the check directory.
        using (var project = WorkspaceFileSystem.OpenExistingDirectoryChain(root.ProjectDirectory, []))
        using (var caches = project.EnsureDirectory(ExecutionRootLayout.CachesDirectory, "project caches"))
        using (var checks = caches.EnsureDirectory(CacheDirectory, "project-check caches"))
        using (var owner = checks.EnsureDirectory(conversation, "project-check caches"))
        using (owner.EnsureDirectory(name, "project-check cache")) { }
        var directory = ScratchDirectory(root, pack, check);
        // The previous run wrote "tmp" (it may be a link it planted): removed without following links.
        DeleteTree(Path.Combine(directory, "tmp"));
        foreach (var child in new[] { "home", "tmp", "cache", "config", "data", "state" })
            Directory.CreateDirectory(Path.Combine(directory, child));
        File.WriteAllText(Path.Combine(root.ScratchParent, conversation, name + ".used"), "");
    }

    // A check directory over its bound is deleted after the run: the next run is cold but the
    // volume stays bounded.
    private string? EnforceScratchBound(ProjectCheckRoot root, InstalledLanguagePack pack, LanguagePackProjectCheck check)
    {
        var directory = Path.Combine(root.ScratchParent, root.ConversationId.ToString("D"), ScratchName(pack, check));
        var size = TreeBytes(directory);
        if (size <= Options.MaximumProjectCheckCacheBytes) return null;
        DeleteTree(directory);
        return $"Its cache ({size >> 20} MiB) exceeded {Options.MaximumProjectCheckCacheBytes >> 20} MiB and was cleared; the next run starts cold.";
    }

    /// <summary>
    /// Removes check caches of worktrees that no longer exist and caches unused for the age bound,
    /// then the least recently used ones until the project's caches fit the project bound.
    /// </summary>
    internal void PruneScratch(ProjectCheckRoot root)
    {
        if (!Directory.Exists(root.ScratchParent)) return;
        var worktrees = Path.Combine(root.ProjectDirectory, ExecutionRootLayout.WorktreesDirectory);
        var now = DateTime.UtcNow;
        var live = new List<(string Directory, DateTime Used, long Bytes)>();
        foreach (var owner in Directory.EnumerateDirectories(root.ScratchParent, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            var name = Path.GetFileName(owner);
            if (!Guid.TryParseExact(name, "D", out _) || !Directory.Exists(Path.Combine(worktrees, name)))
            {
                DeleteTree(owner);
                continue;
            }
            foreach (var check in Directory.EnumerateDirectories(owner, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                var stamp = new FileInfo(check + ".used");
                var used = stamp.Exists ? stamp.LastWriteTimeUtc : Directory.GetLastWriteTimeUtc(check);
                if (now - used > Options.ProjectCheckCacheAge)
                {
                    DeleteTree(check);
                    stamp.Delete();
                    continue;
                }
                live.Add((check, used, TreeBytes(check)));
            }
        }
        var total = live.Sum(item => item.Bytes);
        foreach (var (directory, _, bytes) in live.OrderBy(item => item.Used))
        {
            if (total <= Options.MaximumProjectCacheBytes) break;
            DeleteTree(directory);
            File.Delete(directory + ".used");
            total -= bytes;
        }
    }

    private static readonly EnumerationOptions TreeOptions = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    internal static long TreeBytes(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", TreeOptions)) total += file.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return total;
    }

    /// <summary>
    /// Removes <paramref name="path"/> and everything beneath it. Its parent path is the sidecar's own
    /// (checks cannot write it); beneath it check processes wrote freely, so every entry is opened
    /// relative to its parent's descriptor without following links: a link (also at
    /// <paramref name="path"/> itself) is unlinked, never its target, and each directory is made
    /// owner-writable through its own descriptor (check output may hold read-only directories)
    /// before its entries are removed. A missing path is nothing to do.
    /// </summary>
    internal static void DeleteTree(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        using var parent = OpenDirectoryHandle(AtCurrentDirectory, Path.GetDirectoryName(full)
            ?? throw new IOException("A project-check cache has no parent directory."), follow: true);
        if (parent is null) return;
        DeleteEntry(parent, Path.GetFileName(full), 0);
    }

    private const int AtCurrentDirectory = -100;
    private const int OpenPathDirectoryNoFollow = 0x200000 | 0x10000 | 0x20000 | 0x80000; // O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC
    private const int AtRemoveDirectory = 0x200;
    private const int ErrorNotFound = 2;
    private const int ErrorNotDirectory = 20;
    private const int ErrorSymlinkLoop = 40;
    private const int MaximumDeleteDepth = 256;

    private static void DeleteEntry(SafeHandle parent, string name, int depth)
    {
        using (var directory = OpenDirectoryHandle(Descriptor(parent), name, follow: false))
        {
            if (directory is null)
            {
                // Not a directory (a file, a link or a special file): the entry itself goes.
                Unlink(parent, name, 0);
                return;
            }
            if (depth >= MaximumDeleteDepth) throw new IOException($"A project-check cache is nested deeper than {MaximumDeleteDepth} directories.");
            var pinned = $"/proc/self/fd/{Descriptor(directory)}";
            // chmod through the descriptor's own /proc link reaches exactly the opened directory.
            File.SetUnixFileMode(pinned, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var entry in Directory.EnumerateFileSystemEntries(pinned).Select(Path.GetFileName).ToArray())
                DeleteEntry(directory, entry!, depth + 1);
        }
        Unlink(parent, name, AtRemoveDirectory);
    }

    // A directory descriptor, or null when the entry is missing or (without following) not a directory.
    private static SafeFileHandle? OpenDirectoryHandle(int parent, string name, bool follow)
    {
        var descriptor = OpenAt(parent, name, follow ? OpenPathDirectoryNoFollow & ~0x20000 : OpenPathDirectoryNoFollow);
        if (descriptor >= 0) return new SafeFileHandle(descriptor, ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorNotFound || (error is ErrorNotDirectory or ErrorSymlinkLoop && !follow)) return null;
        throw new IOException($"Could not open project-check cache entry {name}: {new System.ComponentModel.Win32Exception(error).Message}.");
    }

    private static void Unlink(SafeHandle parent, string name, int flags)
    {
        if (UnlinkAt(Descriptor(parent), name, flags) == 0) return;
        var error = Marshal.GetLastPInvokeError();
        if (error != ErrorNotFound)
            throw new IOException($"Could not remove project-check cache entry {name}: {new System.ComponentModel.Win32Exception(error).Message}.");
    }

    private static int Descriptor(SafeHandle handle) => handle.DangerousGetHandle().ToInt32();

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAt(int directory, string path, int flags);

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnlinkAt(int directory, string path, int flags);

    // ---- Resource sampling ----

    [LibraryImport("libc", EntryPoint = "sysconf")]
    private static partial long SystemConfiguration(int name);

    private static readonly Lazy<long> ClockTicks = new(() =>
    {
        const int ClockTicksName = 2; // _SC_CLK_TCK
        var ticks = SystemConfiguration(ClockTicksName);
        return ticks > 0 ? ticks : 100;
    });

    /// <summary>
    /// CPU time of a process tree from /proc: each live process's own and reaped children's user
    /// and system time. Sampled, so time of descendants that exit between samples is counted once
    /// their parent reaps them; null when unreadable.
    /// </summary>
    internal static long? TreeCpuMilliseconds(int rootPid, string procRoot = "/proc")
    {
        var stats = new Dictionary<int, (int Parent, long Ticks)>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(procRoot))
            {
                if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
                try
                {
                    var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                    // Fields after the command: state(0) ppid(1) ... utime(11) stime(12) cutime(13) cstime(14).
                    if (fields.Length > 14 && int.TryParse(fields[1], out var parent))
                        stats[pid] = (parent, fields[11..15].Sum(field => long.Parse(field, System.Globalization.CultureInfo.InvariantCulture)));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        if (!stats.ContainsKey(rootPid)) return null;
        var tree = new HashSet<int> { rootPid };
        bool added;
        do
        {
            added = false;
            foreach (var (pid, (parent, _)) in stats)
                if (tree.Contains(parent) && tree.Add(pid)) added = true;
        } while (added);
        return tree.Sum(pid => stats[pid].Ticks) * 1000 / ClockTicks.Value;
    }

    /// <summary>Bounded capture of one stream: the first <c>limit</c> bytes, and optionally a tail for error messages.</summary>
    private sealed class PrefixCapture(int limit, int tail = 0)
    {
        private readonly MemoryStream _prefix = new();
        private readonly Queue<byte[]> _tail = new();
        private int _tailBytes;
        internal bool Overflowed { get; private set; }

        internal async Task DrainAsync(Stream stream)
        {
            var chunk = new byte[65_536];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read == 0) return;
                    lock (_prefix)
                    {
                        var room = (int)Math.Max(0, limit - _prefix.Length);
                        if (room > 0) _prefix.Write(chunk, 0, Math.Min(room, read));
                        if (read > room && limit > 0) Overflowed = true;
                        if (tail > 0)
                        {
                            _tail.Enqueue(chunk[..read]);
                            _tailBytes += read;
                            while (_tailBytes - _tail.Peek().Length >= tail) _tailBytes -= _tail.Dequeue().Length;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        }

        internal byte[] ToArray() { lock (_prefix) return _prefix.ToArray(); }

        internal string Tail
        {
            get
            {
                lock (_prefix)
                {
                    var bytes = _tail.SelectMany(part => part).ToArray();
                    var text = Encoding.UTF8.GetString(bytes.Length > tail ? bytes[^tail..] : bytes);
                    return text;
                }
            }
        }
    }
}
