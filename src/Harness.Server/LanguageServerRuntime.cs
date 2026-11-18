using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Execution-container language-server limits. The execution container has 2 CPU / 3 GiB shared with commands,
/// PTYs and browsers, so the defaults are conservative: three concurrent (root, pack) sessions,
/// 1.5 GiB of language-server resident memory in total. A session stays warm for its pack's idle
/// grace (<c>idle_timeout_minutes</c>, else <see cref="IdleTimeout"/>) so a conversation does not pay
/// cold starts and re-indexing between turns; memory needs win over warmth: admission evicts the
/// least recently used idle session, and housekeeping stops idle sessions while the execution container's
/// cgroup working set is above <see cref="MemoryPressureRatio"/> of its limit. Housekeeping runs
/// only while sessions exist. Each server's own soft limit
/// comes from its manifest (<c>memory_limit_mib</c>). Project checks run one at a time within
/// the <c>ProjectCheck</c> bounds (docs/language-packs.md#project-checks).
/// </summary>
internal sealed record LanguageRuntimeOptions
{
    internal int MaximumSessions { get; init; } = 3;
    internal long MemoryBudgetBytes { get; init; } = 1536L << 20;
    internal TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(60);
    internal string CgroupDirectory { get; init; } = "/sys/fs/cgroup";
    internal double MemoryPressureRatio { get; init; } = 0.8;
    internal int MaximumProjectCheckItems { get; init; } = LanguagePackProjectChecks.MaximumItemsPerCheck;
    internal int MaximumProjectCheckOutputBytes { get; init; } = 4 << 20;
    internal int MaximumProjectCheckFiles { get; init; } = 5_000;
    internal long MaximumProjectCheckResidentBytes { get; init; } = 1536L << 20;
    internal long MaximumProjectCheckCacheBytes { get; init; } = 2L << 30;
    internal long MaximumProjectCacheBytes { get; init; } = 6L << 30;
    internal TimeSpan ProjectCheckCacheAge { get; init; } = TimeSpan.FromDays(14);
    internal TimeSpan HousekeepingInterval { get; init; } = TimeSpan.FromSeconds(15);
    internal int MaximumOpenDocuments { get; init; } = 64;
    internal int MaximumDocumentBytes { get; init; } = 1 << 20;
    internal int MaximumMessageBytes { get; init; } = 16 << 20;
    internal int MaximumDiagnosticsPerFile { get; init; } = 500;
    internal int MaximumDiagnosticFiles { get; init; } = 2_000;
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);
    internal int MaximumCrashes { get; init; } = 5;
    internal TimeSpan CrashWindow { get; init; } = TimeSpan.FromMinutes(10);
    internal TimeSpan MaximumBackoff { get; init; } = TimeSpan.FromSeconds(60);
    internal int MaximumConcurrentFormatters { get; init; } = 2;
    internal bool UseTrustedLauncher { get; init; } = true;
    internal string ToolsRoot { get; init; } = LanguagePackFiles.ExecutionMountRoot;
}

/// <summary>
/// An execution root as the execution container resolved it: a stable key, its directory and, for coding
/// worktrees, the sandbox policy every pack process runs under (null: the agent-workspace rules).
/// </summary>
internal sealed record LanguageRoot(string Key, string Directory, ExecSandboxPolicy? Policy = null);

internal sealed record LanguageDiagnostic(
    string Severity, int Line, int Column, string Message, string? Source, string? Code);

internal sealed record LanguageFileDiagnostics(string Path, IReadOnlyList<LanguageDiagnostic> Diagnostics, bool Complete);

/// <summary>Outcome vocabulary shared by every language operation (see docs/language-packs.md).</summary>
internal static class LanguageStatus
{
    internal const string Ok = "ok";
    internal const string Starting = "starting";
    internal const string Timeout = "timeout";
    internal const string Unavailable = "unavailable";
    internal const string Unsupported = "unsupported";
    internal const string Failed = "failed";
}

internal sealed class LanguageOperationException(string status, string message) : Exception(message)
{
    internal string Status { get; } = status;
}

/// <summary>
/// Owns every language-server session in the execution container: one per (execution root, pack), started on
/// first use, stopped after <see cref="LanguageRuntimeOptions.IdleTimeout"/>, when its pack is no
/// longer published, or when a server exceeds its memory limit. Crashes restart with exponential
/// backoff; too many crashes in the crash window disable the session for that window. Servers are
/// launched exactly like commands: through the trusted launcher (Landlock rooted at the execution
/// root, the tools volume read-only under <c>/opt</c>), with the command environment.
/// </summary>
internal sealed class LanguageServerManager : IAsyncDisposable
{
    private readonly LanguageRuntimeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<string, LanguageSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly SemaphoreSlim _formatters;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _stops = [];
    // The housekeeping loop, guarded by _admission: started by the first admission and ended by
    // the pass that finds no session left, so an unused runtime has no timer and does no work.
    private Task? _housekeeping;
    private readonly LanguagePackFiles _files;

    internal LanguageServerManager(LanguageRuntimeOptions? options = null, TimeProvider? timeProvider = null, ILogger? logger = null)
    {
        _options = options ?? new LanguageRuntimeOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _files = new LanguagePackFiles(_options.ToolsRoot);
        _formatters = new SemaphoreSlim(_options.MaximumConcurrentFormatters, _options.MaximumConcurrentFormatters);
    }

    /// <summary>Whether the housekeeping loop is running (it runs only while sessions exist).</summary>
    internal bool HousekeepingActive => Volatile.Read(ref _housekeeping) is not null;

    internal LanguageRuntimeOptions Options => _options;

    internal ILogger? Logger => _logger;

    /// <summary>Resolves a published pack by id and exact version; a changed index is reported, not followed.</summary>
    internal InstalledLanguagePack ResolvePack(string id, string version)
    {
        LanguagePackIndexEntry? entry;
        try { entry = _files.ReadIndex().FirstOrDefault(item => item.Id == id); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            throw new LanguageOperationException(LanguageStatus.Unavailable, "The language-pack index could not be read: " + exception.Message);
        }
        if (entry is null || entry.Version != version)
            throw new LanguageOperationException(LanguageStatus.Unavailable,
                $"Language pack {id} {version} is not the published version in the execution runtime (published: {entry?.Version ?? "none"}).");
        try { return _files.ReadInstalled(entry); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException or UnauthorizedAccessException)
        {
            throw new LanguageOperationException(LanguageStatus.Unavailable, $"Language pack {id} {version} failed verification: {exception.Message}");
        }
    }

    /// <summary>
    /// Synchronizes one document and waits (bounded) for its diagnostics. When the document was not
    /// yet open and <paramref name="baselineContent"/> is given, the baseline is opened and analysed
    /// first so the caller can compute a before/after delta; an open document's current analysis is
    /// the baseline otherwise.
    /// </summary>
    internal async Task<LanguageSyncResult> SyncAsync(LanguageRoot root, InstalledLanguagePack pack, string path,
        string? content, string? baselineContent, TimeSpan wait, CancellationToken cancellationToken)
    {
        var deadline = Deadline(wait);
        var session = await AcquireAsync(root, pack, cancellationToken);
        try
        {
            if (!await session.WaitReadyAsync(Remaining(deadline), cancellationToken))
                return LanguageSyncResult.NotReady(session.DescribeNotReady());
            content ??= ReadDocument(root, path);
            IReadOnlyList<LanguageDiagnostic>? baseline = null;
            var baselineComplete = false;
            if (await session.OpenBaselineAsync(path, baselineContent, cancellationToken) is { } open)
                (baseline, baselineComplete) = open;
            else if (baselineContent is not null)
            {
                var half = DateTimeOffset.UtcNow + (deadline - DateTimeOffset.UtcNow) / 2;
                var before = await session.UpdateAndWaitAsync(path, baselineContent, half, cancellationToken);
                baseline = before.Diagnostics;
                baselineComplete = before.Complete;
            }
            var after = await session.UpdateAndWaitAsync(path, content, deadline, cancellationToken);
            return new LanguageSyncResult(after.Complete ? LanguageStatus.Ok : LanguageStatus.Timeout, null,
                baseline, baselineComplete, after.Diagnostics, after.Complete);
        }
        finally
        {
            session.Release();
        }
    }

    /// <summary>Current diagnostics for one file (opened from disk and analysed) or every analysed file under a directory.</summary>
    internal async Task<LanguageDiagnosticsResult> DiagnosticsAsync(LanguageRoot root, InstalledLanguagePack pack,
        string? path, bool directory, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (directory)
        {
            // Listing analysed files never starts (or evicts for) a server: a new one has analysed nothing.
            // A listing is a use: it keeps the session's analysis warm, but never starts a server.
            var known = _sessions.TryGetValue(SessionKey(root, pack), out var running)
                        && running.Pack.Manifest.Sha256 == pack.Manifest.Sha256
                ? running.Touch().KnownDiagnostics(path)
                : [];
            return new LanguageDiagnosticsResult(LanguageStatus.Ok, null, known, known.Count);
        }
        var deadline = Deadline(wait);
        var session = await AcquireAsync(root, pack, cancellationToken);
        try
        {
            if (!await session.WaitReadyAsync(Remaining(deadline), cancellationToken))
                return new LanguageDiagnosticsResult(LanguageStatus.Starting, session.DescribeNotReady(), [], 0);
            var file = path ?? throw new LanguageOperationException(LanguageStatus.Failed, "A file path is required.");
            var analysed = await session.UpdateAndWaitAsync(file, ReadDocument(root, file), deadline, cancellationToken);
            return new LanguageDiagnosticsResult(analysed.Complete ? LanguageStatus.Ok : LanguageStatus.Timeout, null,
                [new LanguageFileDiagnostics(file, analysed.Diagnostics, analysed.Complete)], 1);
        }
        finally
        {
            session.Release();
        }
    }

    internal async Task<JsonObject> NavigateAsync(LanguageRoot root, InstalledLanguagePack pack, LanguageNavigation request,
        CancellationToken cancellationToken)
    {
        var deadline = Deadline(_options.RequestTimeout);
        var session = await AcquireAsync(root, pack, cancellationToken);
        try
        {
            if (!await session.WaitReadyAsync(Remaining(deadline), cancellationToken))
                throw new LanguageOperationException(LanguageStatus.Starting, session.DescribeNotReady());
            return await session.NavigateAsync(request, ReadDocument(root, request.Path), deadline, cancellationToken);
        }
        finally
        {
            session.Release();
        }
    }

    /// <summary>
    /// Runs the pack formatter confined to the root. Stdin mode returns the formatted text;
    /// in-place mode returns null text after a successful run (the caller re-reads the file).
    /// </summary>
    internal async Task<LanguageFormatResult> FormatAsync(LanguageRoot root, InstalledLanguagePack pack, string path,
        string? content, CancellationToken cancellationToken)
    {
        var formatter = pack.Manifest.Formatter
            ?? throw new LanguageOperationException(LanguageStatus.Unsupported, $"Language pack {pack.Id} has no formatter.");
        RequireTools(pack);
        if (!_formatters.Wait(0))
            if (!await _formatters.WaitAsync(TimeSpan.FromSeconds(formatter.TimeoutSeconds), cancellationToken))
                throw new LanguageOperationException(LanguageStatus.Timeout, "Formatter capacity is busy; the file was left as edited.");
        try
        {
            var file = Path.Combine(root.Directory, path);
            var argv = new[] { pack.Manifest.Expand(formatter.Command, pack.Directory, root.Directory, file) }
                .Concat(formatter.Args.Select(argument => pack.Manifest.Expand(argument, pack.Directory, root.Directory, file)))
                .ToArray();
            var stopwatch = Stopwatch.StartNew();
            var input = formatter.Mode == LanguagePackFormatterMode.Stdin
                ? content ?? ReadDocument(root, path)
                : null;
            var (exitCode, stdout, stderr, timedOut, cleanup) = await LanguageProcess.RunAsync(root, pack, argv, formatter.Environment,
                input, _options.MaximumDocumentBytes * 2, TimeSpan.FromSeconds(formatter.TimeoutSeconds),
                _options.UseTrustedLauncher, cancellationToken);
            if (timedOut)
                return new LanguageFormatResult(LanguageStatus.Timeout, null,
                    cleanup is null
                        ? $"Formatter {formatter.Id} exceeded {formatter.TimeoutSeconds} s and was stopped."
                        : $"Formatter {formatter.Id} exceeded {formatter.TimeoutSeconds} s; it was stopped, but {cleanup}.",
                    stopwatch.ElapsedMilliseconds);
            if (exitCode != 0)
                return new LanguageFormatResult(LanguageStatus.Failed, null,
                    $"Formatter {formatter.Id} exited with {exitCode}: {TextBounds.BoundDiagnostic(stderr.Trim(), 1_000)}",
                    stopwatch.ElapsedMilliseconds);
            if (formatter.Mode == LanguagePackFormatterMode.InPlace)
                return new LanguageFormatResult(LanguageStatus.Ok, null, null, stopwatch.ElapsedMilliseconds);
            string text;
            try { text = LanguagePackText.StrictUtf8.GetString(stdout); }
            catch (DecoderFallbackException)
            {
                return new LanguageFormatResult(LanguageStatus.Failed, null, $"Formatter {formatter.Id} output is not UTF-8.",
                    stopwatch.ElapsedMilliseconds);
            }
            return new LanguageFormatResult(LanguageStatus.Ok, text, null, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            _formatters.Release();
        }
    }

    internal IReadOnlyList<LanguageSessionStatus> Status() =>
        _sessions.Values.OrderBy(session => session.Key, StringComparer.Ordinal).Select(session => session.Describe()).ToArray();

    internal string ReadDocument(LanguageRoot root, string path)
    {
        var read = LanguagePackText.ReadConfined(root.Directory, path, _options.MaximumDocumentBytes);
        if (read.Text is not null) return read.Text;
        throw new LanguageOperationException(read.Exists ? LanguageStatus.Unsupported : LanguageStatus.Failed,
            read.Exists ? $"{path}: {read.Problem}." : $"{path} does not exist.");
    }

    private static string SessionKey(LanguageRoot root, InstalledLanguagePack pack) => root.Key + "|" + pack.Id;

    // Sessions leaving the table are stopped after the admission lock is released: a slow or
    // wedged shutdown never blocks other roots' requests.
    private async Task<LanguageSession> AcquireAsync(LanguageRoot root, InstalledLanguagePack pack, CancellationToken cancellationToken)
    {
        RequireTools(pack);
        var key = SessionKey(root, pack);
        var retired = new List<(LanguageSession Session, string Reason)>();
        LanguageSession session;
        await _admission.WaitAsync(cancellationToken);
        try
        {
            if (_stopping.IsCancellationRequested)
                throw new LanguageOperationException(LanguageStatus.Unavailable, "The execution runtime is stopping.");
            var linters = pack.Manifest.Linters.Any(linter => linter.WhenFiles.Count > 0)
                ? LanguageSession.ApplicableLinters(root, pack)
                : pack.Manifest.Linters;
            if (_sessions.TryGetValue(key, out var existing)
                && existing.Pack.Manifest.Sha256 == pack.Manifest.Sha256 && existing.Root.Directory == root.Directory
                && existing.Linters.Select(linter => linter.Id).SequenceEqual(linters.Select(linter => linter.Id)))
            {
                existing.Acquire();
                existing.EnsureRunning();
                return existing;
            }
            if (existing is not null && _sessions.TryRemove(key, out _))
                retired.Add((existing, existing.Pack.Manifest.Sha256 == pack.Manifest.Sha256 && existing.Root.Directory == root.Directory
                    ? "a linter's configuration file appeared or was removed"
                    : "its language pack changed"));
            MakeRoom(pack, retired);
            session = new LanguageSession(key, root, pack, _options, _time, _logger);
            _sessions[key] = session;
            session.Acquire();
            session.EnsureRunning();
            _housekeeping ??= Task.Run(HousekeepingLoopAsync);
        }
        finally
        {
            _admission.Release();
            foreach (var (victim, reason) in retired) _ = StopDetachedAsync(victim, reason);
        }
        return session;
    }

    // A background stop has no requester: an unconfirmed cleanup is reported to the execution container log,
    // and the next session sweep continues (one session's failure must not stop the others').
    private async Task StopReportingAsync(LanguageSession session, string reason)
    {
        try { await session.StopAsync(reason); }
        catch (IOException exception)
        {
            _logger?.LogWarning(exception, "Language server session {Session} did not stop cleanly", session.Key);
        }
    }

    private async Task StopDetachedAsync(LanguageSession session, string reason)
    {
        var stop = session.StopAsync(reason);
        lock (_stops) _stops.Add(stop);
        try { await stop; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger?.LogWarning(exception, "Language server session {Session} did not stop cleanly", session.Key);
        }
        finally
        {
            lock (_stops) _stops.Remove(stop);
        }
    }

    // Removes least recently used idle sessions until the session count and memory budget admit
    // the new one; the caller stops them (also when admission then fails). Running sessions are
    // measured now (housekeeping samples are up to an interval old); a session not yet measured
    // counts at its full limits.
    private void MakeRoom(InstalledLanguagePack pack, List<(LanguageSession Session, string Reason)> retired)
    {
        var needed = Budget(pack);
        while (true)
        {
            var sessions = _sessions.Values.ToArray();
            var resident = sessions.Sum(session => session.MeasureResidentBytes() ?? Budget(session.Pack));
            if (sessions.Length < _options.MaximumSessions && resident + needed <= _options.MemoryBudgetBytes) return;
            var victim = sessions.Where(session => !session.InUse).OrderBy(session => session.LastUsed).FirstOrDefault()
                ?? throw new LanguageOperationException(LanguageStatus.Unavailable,
                    $"Language-server capacity is in use ({sessions.Length} of {_options.MaximumSessions} sessions, " +
                    $"{resident >> 20} MiB of {_options.MemoryBudgetBytes >> 20} MiB); retry after current requests finish.");
            _sessions.TryRemove(victim.Key, out _);
            retired.Add((victim, "evicted to make room for another language server"));
        }
    }

    // A session's planning size until it is measured: its server's and linters' limits.
    private static long Budget(InstalledLanguagePack pack) =>
        ((long)pack.Manifest.LanguageServer.MemoryLimitMiB + pack.Manifest.Linters.Sum(linter => linter.MemoryLimitMiB)) << 20;

    private static void RequireTools(InstalledLanguagePack pack)
    {
        foreach (var requirement in pack.Manifest.Requires)
            if (!File.Exists(requirement.Path))
                throw new LanguageOperationException(LanguageStatus.Unavailable,
                    $"Language pack {pack.Id} requires {requirement.Name} at {requirement.Path}, which this execution image does not provide.");
    }

    // Request waits use the wall clock; the injected TimeProvider governs session lifecycle
    // (idle, backoff, crash window) only.
    private static DateTimeOffset Deadline(TimeSpan wait) => DateTimeOffset.UtcNow + wait;

    private static TimeSpan Remaining(DateTimeOffset deadline)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }

    private async Task HousekeepingLoopAsync()
    {
        using var timer = new PeriodicTimer(_options.HousekeepingInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token))
            {
                try { await HousekeepAsync(); }
                catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
                {
                    // One failed pass must not end idle, unpublish and memory enforcement.
                    _logger?.LogWarning(exception, "Language-server housekeeping pass failed");
                }
                // Sessions enter and leave the table under the admission lock, so the next
                // admission sees the cleared loop and starts a new one.
                await _admission.WaitAsync(_stopping.Token);
                try
                {
                    if (_sessions.IsEmpty)
                    {
                        _housekeeping = null;
                        return;
                    }
                }
                finally
                {
                    _admission.Release();
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    /// <summary>Stops idle, oversized and unpublished sessions (also called directly by tests).</summary>
    internal async Task HousekeepAsync()
    {
        IReadOnlyList<LanguagePackIndexEntry>? index = null;
        try { index = _files.ReadIndex(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { }
        var now = _time.GetUtcNow();
        foreach (var session in _sessions.Values.ToArray())
        {
            string? reason = null;
            if (index is not null && !index.Any(entry => entry.Id == session.Pack.Id && entry.ManifestSha256 == session.Pack.Manifest.Sha256))
                reason = "its language pack is no longer published";
            else if (session.IsIdleFor(IdleGrace(session.Pack), now))
                reason = "it was idle";
            else if (session.MeasureMemory() is { } exceeded)
            {
                await session.FailAsync(exceeded);
                continue;
            }
            if (reason is null) continue;
            await _admission.WaitAsync();
            try
            {
                // A use (admission, release or a listing's touch) since the check above keeps the session.
                if (reason == "it was idle" && !session.IsIdleFor(IdleGrace(session.Pack), _time.GetUtcNow())) continue;
                _sessions.TryRemove(new KeyValuePair<string, LanguageSession>(session.Key, session));
            }
            finally
            {
                _admission.Release();
            }
            await StopReportingAsync(session, reason);
        }
        await RelieveMemoryPressureAsync();
    }

    /// <summary>A session's idle grace: its language server's <c>idle_timeout_minutes</c>, else the runtime default.</summary>
    internal TimeSpan IdleGrace(InstalledLanguagePack pack) =>
        pack.Manifest.LanguageServer.IdleTimeoutMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : _options.IdleTimeout;

    /// <summary>
    /// The execution container's cgroup working set as a fraction of its limit: cgroup v2 <c>memory.current</c>
    /// less the <c>inactive_file</c> page cache of <c>memory.stat</c> (what the kubelet counts as the
    /// working set; the kernel reclaims inactive cache before it OOM-kills), over <c>memory.max</c>.
    /// Without a readable <c>memory.stat</c> the whole usage counts. Null without a readable, finite limit.
    /// </summary>
    internal double? MemoryPressure()
    {
        try
        {
            var limit = File.ReadAllText(Path.Combine(_options.CgroupDirectory, "memory.max")).Trim();
            if (limit == "max" || !long.TryParse(limit, out var maximum) || maximum <= 0) return null;
            if (!long.TryParse(File.ReadAllText(Path.Combine(_options.CgroupDirectory, "memory.current")).Trim(), out var current))
                return null;
            return (double)Math.Max(0, current - InactiveFileBytes()) / maximum;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private long InactiveFileBytes()
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(_options.CgroupDirectory, "memory.stat")))
                if (line.StartsWith("inactive_file ", StringComparison.Ordinal))
                    return long.TryParse(line.AsSpan("inactive_file ".Length), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var bytes) ? bytes : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return 0;
    }

    // Warm idle sessions yield to commands: under cgroup memory pressure the least recently used
    // idle sessions stop, one per pass at most per 0.05 of excess, until the pressure is gone.
    private async Task RelieveMemoryPressureAsync()
    {
        if (MemoryPressure() is not { } pressure || pressure < _options.MemoryPressureRatio) return;
        var victims = (int)Math.Ceiling((pressure - _options.MemoryPressureRatio) / 0.05);
        foreach (var session in _sessions.Values.Where(session => !session.InUse).OrderBy(session => session.LastUsed).Take(Math.Max(1, victims)).ToArray())
        {
            await _admission.WaitAsync();
            try
            {
                if (session.InUse) continue;
                _sessions.TryRemove(new KeyValuePair<string, LanguageSession>(session.Key, session));
            }
            finally
            {
                _admission.Release();
            }
            _logger?.LogInformation("Stopping idle language server session {Session} under execution-container memory pressure ({Pressure:P0})",
                session.Key, pressure);
            await StopReportingAsync(session, "the owner's execution container needed its memory");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        // Admission refuses new sessions (and loops) once _stopping is set (checked under the admission lock).
        await _admission.WaitAsync();
        var housekeeping = _housekeeping;
        _admission.Release();
        if (housekeeping is not null)
        {
            try { await housekeeping; }
            catch (OperationCanceledException) { }
        }
        await _admission.WaitAsync();
        var sessions = _sessions.Values.ToArray();
        _sessions.Clear();
        _admission.Release();
        Task[] detached;
        lock (_stops) detached = [.. _stops];
        await Task.WhenAll(sessions.Select(session => session.StopAsync("the execution runtime is stopping")).Concat(detached));
    }
}

internal sealed record LanguageSyncResult(
    string Status, string? Message, IReadOnlyList<LanguageDiagnostic>? Baseline, bool BaselineComplete,
    IReadOnlyList<LanguageDiagnostic> Current, bool Complete)
{
    internal static LanguageSyncResult NotReady(string message) =>
        new(LanguageStatus.Starting, message, null, false, [], false);
}

internal sealed record LanguageDiagnosticsResult(
    string Status, string? Message, IReadOnlyList<LanguageFileDiagnostics> Files, int AnalysedFiles);

internal sealed record LanguageFormatResult(string Status, string? Content, string? Message, long DurationMilliseconds);

internal sealed record LanguageNavigation(string Action, string Path, int Line, int Column, string? NewName, string? Query);

internal sealed record LanguageSessionStatus(
    string PackId, string PackVersion, string RootKey, string State, long? RssBytes, DateTimeOffset StartedAt,
    DateTimeOffset LastUsedAt, int Restarts, int OpenDocuments, string? Error);

/// <summary>Starting confined pack processes (language servers, linters, formatters) and observing their resources.</summary>
internal static class LanguageProcess
{
    /// <summary>
    /// Bound of a pack process's argv in UTF-8 bytes (each argument plus its terminator). The launcher
    /// receives every argument as its own argv string (<c>--exec</c>), so the per-string MAX_ARG_STRLEN
    /// no longer applies; the whole argv and environment share ARG_MAX (a quarter of the 8 MiB stack
    /// limit, 2 MiB). Half of it leaves the environment and the launcher's own arguments ample room.
    /// </summary>
    internal const int MaximumCommandBytes = 1 << 20;

    /// <summary>The bytes <paramref name="argument"/> adds to the argv (UTF-8 with its terminator).</summary>
    internal static int ArgumentBytes(string argument) => Encoding.UTF8.GetByteCount(argument) + 1;

    /// <summary>The argv bytes of <paramref name="argv"/>.</summary>
    internal static long CommandBytes(IEnumerable<string> argv) => argv.Sum(argument => (long)ArgumentBytes(argument));

    /// <param name="overrides">Already expanded variables applied last (project checks: their scratch HOME and offline settings).</param>
    internal static Process Start(LanguageRoot root, InstalledLanguagePack pack, IReadOnlyList<string> argv,
        IReadOnlyDictionary<string, string> environment, bool useTrustedLauncher, IReadOnlyDictionary<string, string>? overrides = null)
    {
        if (argv.Count == 0 || !Path.IsPathFullyQualified(argv[0]))
            throw new LanguageOperationException(LanguageStatus.Failed,
                "The language-pack command does not expand to an absolute program path.");
        var commandBytes = CommandBytes(argv);
        if (commandBytes > MaximumCommandBytes)
            throw new LanguageOperationException(LanguageStatus.Failed,
                $"The command line is {commandBytes} bytes, above the {MaximumCommandBytes} byte bound.");
        var startInfo = ExecSandbox.BuildProgramStartInfo(root.Directory, argv, useTrustedLauncher, root.Policy);
        ExecTool.ApplyEnvironment(startInfo, root.Directory, root.Policy);
        // The pack's own toolchain applies even before it is visible through the published index.
        // Normally already present through the published index; a tools root other than the
        // execution-container mount (tests) still gets it, after the root's .tools/bin like the command PATH.
        var current = startInfo.Environment["PATH"]!.Split(':').ToList();
        var toolchainPath = pack.Manifest.Toolchain.Path.Select(entry => pack.Manifest.Expand(entry, pack.Directory))
            .Where(entry => !current.Contains(entry, StringComparer.Ordinal)).ToArray();
        if (toolchainPath.Length > 0)
        {
            current.InsertRange(1, toolchainPath);
            startInfo.Environment["PATH"] = string.Join(':', current);
        }
        foreach (var (name, value) in pack.Manifest.Toolchain.Environment)
            startInfo.Environment[name] = pack.Manifest.Expand(value, pack.Directory);
        foreach (var (name, value) in environment)
            startInfo.Environment[name] = pack.Manifest.Expand(value, pack.Directory, root.Directory);
        foreach (var (name, value) in overrides ?? new Dictionary<string, string>())
            startInfo.Environment[name] = value;
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start()) throw new LanguageOperationException(LanguageStatus.Failed, "The language-pack process could not be started.");
        return process;
    }

    /// <summary>
    /// Runs a short-lived pack process with bounded stdout and a stderr tail. <c>CleanupFailure</c>
    /// is set when the process had to be stopped and its stop could not be confirmed.
    /// </summary>
    internal static async Task<(int ExitCode, byte[] Stdout, string Stderr, bool TimedOut, string? CleanupFailure)> RunAsync(LanguageRoot root,
        InstalledLanguagePack pack, IReadOnlyList<string> argv, IReadOnlyDictionary<string, string> environment,
        string? stdin, int maximumStdout, TimeSpan timeout, bool useTrustedLauncher, CancellationToken cancellationToken)
    {
        using var process = Start(root, pack, argv, environment, useTrustedLauncher);
        var stdout = new BoundedBuffer(maximumStdout);
        var stderr = new BoundedBuffer(4_096, keepTail: true);
        var stdoutTask = stdout.DrainAsync(process.StandardOutput.BaseStream);
        var stderrTask = stderr.DrainAsync(process.StandardError.BaseStream);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            try
            {
                if (stdin is not null)
                    await process.StandardInput.BaseStream.WriteAsync(LanguagePackText.StrictUtf8.GetBytes(stdin), deadline.Token);
                // Closing flushes the writer, which also meets the broken pipe of an early exit.
                process.StandardInput.Close();
            }
            catch (IOException) { /* The process exited before reading its input; its exit status reports why. */ }
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var cleanup = await StopAsync(process, useTrustedLauncher);
            return (-1, [], stderr.Text, true, cleanup);
        }
        catch (Exception failure)
        {
            if (await StopAsync(process, useTrustedLauncher) is { } cleanup) throw WithCleanupFailure(failure, cleanup);
            throw;
        }
        if (stdout.Overflowed)
            return (-1, [], $"output exceeded {maximumStdout} bytes", false, null);
        return (process.ExitCode, stdout.ToArray(), stderr.Text, false, null);
    }

    /// <summary>
    /// Stops a pack process and its launcher-owned descendants. Null when it had exited or its stop
    /// was confirmed; otherwise why the stop is unconfirmed, for the caller's own outcome (the
    /// process and its descendants may still be running).
    /// </summary>
    internal static async Task<string?> StopAsync(Process process, bool useTrustedLauncher)
    {
        try
        {
            if (process.HasExited) return null;
            await ExecTool.TerminateExecutionAsync(process, process.Id, useTrustedLauncher);
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException
                                          or System.ComponentModel.Win32Exception)
        {
            return "its process could not be confirmed stopped: " + TextBounds.BoundDiagnostic(exception.Message, 300);
        }
    }

    /// <summary>The primary failure, kept (cancellation stays cancellation), with the unconfirmed stop beside it.</summary>
    internal static Exception WithCleanupFailure(Exception primary, string cleanup)
    {
        var message = $"{primary.Message} The language-pack process was then stopped, but {cleanup}.";
        var cause = new AggregateException(primary, new IOException(cleanup));
        return primary is OperationCanceledException cancelled
            ? new OperationCanceledException(message, cause, cancelled.CancellationToken)
            : new IOException(message, cause);
    }

    /// <summary>Resident memory of a process and all of its descendants, from /proc; null when unreadable.</summary>
    internal static long? TreeResidentBytes(int rootPid, string procRoot = "/proc")
    {
        var parents = new Dictionary<int, int>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(procRoot))
            {
                if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
                try
                {
                    var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                    var close = stat.LastIndexOf(')');
                    var fields = stat[(close + 2)..].Split(' ');
                    if (fields.Length > 1 && int.TryParse(fields[1], out var parent)) parents[pid] = parent;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        if (!parents.ContainsKey(rootPid)) return null;
        var tree = new HashSet<int> { rootPid };
        bool added;
        do
        {
            added = false;
            foreach (var (pid, parent) in parents)
                if (tree.Contains(parent) && tree.Add(pid)) added = true;
        } while (added);
        long total = 0;
        foreach (var pid in tree)
        {
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(procRoot, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "status")))
                {
                    if (!line.StartsWith("VmRSS:", StringComparison.Ordinal)) continue;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], out var kib)) total += kib * 1024;
                    break;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return total;
    }

    internal sealed class BoundedBuffer(int limit, bool keepTail = false)
    {
        private readonly MemoryStream _data = new();
        internal bool Overflowed { get; private set; }

        internal async Task DrainAsync(Stream stream)
        {
            var chunk = new byte[16_384];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read == 0) return;
                    lock (_data)
                    {
                        if (keepTail)
                        {
                            _data.Write(chunk, 0, read);
                            if (_data.Length > limit)
                            {
                                var tail = _data.ToArray()[^limit..];
                                _data.SetLength(0);
                                _data.Write(tail);
                            }
                        }
                        else if (_data.Length + read > limit) Overflowed = true;
                        else _data.Write(chunk, 0, read);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        }

        internal byte[] ToArray() { lock (_data) return _data.ToArray(); }

        internal string Text
        {
            get { lock (_data) return Encoding.UTF8.GetString(_data.ToArray()); }
        }
    }
}
