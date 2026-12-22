using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

/// <summary>Why an analysis of a coding worktree was requested (ledger §B1).</summary>
internal enum ProjectAnalysisTrigger
{
    /// <summary>A turn started on a worktree that has never been analysed: runs even while the turn works.</summary>
    Initial,

    /// <summary>A turn ended after changing files: debounced, deferred while a run works in the worktree, supersedes a running analysis.</summary>
    Changed,

    /// <summary>The agent (diagnostics, project scope): runs at once, retries an incomplete result.</summary>
    Requested,

    /// <summary>
    /// The owner (Problems → Re-run): as <see cref="Requested"/>, and it analyses the whole root again even when the
    /// source identity was already analysed completely. What the identity leaves out can change the results
    /// (installed dependencies and other ignored files, the toolchain), and a person asked for this run.
    /// </summary>
    Rerun
}

/// <summary>What a request did: queued behind other work, already running, or nothing to do.</summary>
internal enum ProjectAnalysisActivity { Idle, Queued, Running }

/// <summary>The analysis of one worktree, run by the scheduler at most one at a time per owner.</summary>
internal interface IProjectAnalysisExecutor
{
    /// <summary>
    /// Analyses the worktree unless its source identity was already attempted (automatic triggers) or
    /// already analysed completely (<paramref name="requested"/>); with <paramref name="rerun"/> (the owner's Re-run,
    /// which implies requested) it always analyses, over the whole root. Returns whether anything ran.
    /// </summary>
    Task<ProjectAnalysisOutcome> AnalyzeAsync(Guid ownerUserId, Guid conversationId, bool requested, bool rerun, CancellationToken cancellationToken);
}

internal enum ProjectAnalysisOutcome { Analyzed, Skipped, NotApplicable }

internal sealed record ProjectDiagnosticsSchedulerOptions
{
    /// <summary>Quiet time after the last file-changing turn before an analysis starts.</summary>
    internal TimeSpan ChangeDebounce { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Wall-clock bound of one analysis: the project checks' request budget
    /// (<see cref="LanguagePackProjectChecks.DefaultTimeout"/>, which the checks share and which ends
    /// in recorded <c>timeout</c> results) plus 5 minutes for its transport grace, the worktree
    /// capture, the language-server listings and the persist, so a slow check is recorded rather than
    /// cancelled with the whole analysis (and then re-run by every trigger).
    /// </summary>
    internal TimeSpan AnalysisBudget { get; init; } = LanguagePackProjectChecks.DefaultTimeout + TimeSpan.FromMinutes(5);

    /// <summary>Worktrees with queued work; the oldest automatic request is dropped beyond it.</summary>
    internal int MaximumQueued { get; init; } = 1_024;

    /// <summary>
    /// Analyses running at once across owners, at most one per owner. Each owner's checks run in that owner's own
    /// Pod, whose execution container runs one project check at a time, so this bounds only the server's share (captures,
    /// listings, persists) and keeps one owner's long analysis from holding up everyone else's.
    /// </summary>
    internal int MaximumConcurrent { get; init; } = 4;
}

/// <summary>
/// On-demand scheduling of project analyses (ledger §B1, owner requirement 2026-10-28): nothing runs
/// at startup or on a timer; only coding-conversation activity queues work. Requests never block a
/// turn (in-memory, O(1)); each worktree has at most one queued and one running analysis, and each
/// owner at most one running analysis, so that owner's Pod (2 CPU / 4 GiB for its commands) sees one
/// project check at a time while other owners' analyses proceed in their own Pods, up to
/// <see cref="ProjectDiagnosticsSchedulerOptions.MaximumConcurrent"/>. Automatic (changed-files)
/// requests wait while any run of that worktree is active in this process (the run's own tools come
/// first); a newer change cancels a running analysis it supersedes. Worktree removal and shutdown cancel.
/// </summary>
internal sealed class ProjectDiagnosticsScheduler(IProjectAnalysisExecutor executor, ILogger<ProjectDiagnosticsScheduler> logger,
    ProjectDiagnosticsSchedulerOptions? options = null, TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly ProjectDiagnosticsSchedulerOptions _options = options ?? new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Dictionary<Guid, (Guid Owner, Guid Worktree)> _activeRuns = [];
    private readonly Dictionary<Guid, int> _busy = [];
    private readonly HashSet<Guid> _runningOwners = [];
    private readonly Dictionary<Guid, Task> _running = [];
    private readonly SemaphoreSlim _signal = new(0, 1);

    private sealed class Entry(Guid ownerUserId)
    {
        internal Guid OwnerUserId { get; } = ownerUserId;
        internal bool Pending;
        internal bool Requested;
        internal bool Rerun;
        internal bool Urgent;
        internal DateTimeOffset DueAt;
        internal long Sequence;
        internal CancellationTokenSource? Running;
        internal bool RunningRequested;
        internal bool RunningRerun;
        internal bool Superseded;
    }

    private long _sequence;

    /// <summary>A run (the coding conversation's own or a subagent child's) started working in a worktree.</summary>
    internal void TurnStarted(Guid ownerUserId, Guid runId, Guid worktree)
    {
        lock (_lock)
        {
            if (!_activeRuns.TryAdd(runId, (ownerUserId, worktree))) return;
            _busy[worktree] = _busy.GetValueOrDefault(worktree) + 1;
        }
    }

    /// <summary>
    /// A run settled. When it changed files, the worktree is queued (debounced) and a running analysis
    /// of an older tree is cancelled, since its result would be superseded.
    /// </summary>
    internal void TurnEnded(Guid runId, bool changedFiles)
    {
        Guid owner, worktree;
        lock (_lock)
        {
            if (!_activeRuns.Remove(runId, out var active)) return;
            (owner, worktree) = active;
            if (_busy[worktree] <= 1) _busy.Remove(worktree);
            else _busy[worktree]--;
        }
        if (changedFiles) Request(owner, worktree, ProjectAnalysisTrigger.Changed);
        else Signal();
    }

    internal ProjectAnalysisActivity Request(Guid ownerUserId, Guid worktree, ProjectAnalysisTrigger trigger)
    {
        ProjectAnalysisActivity activity;
        lock (_lock)
        {
            if (!_entries.TryGetValue(worktree, out var entry))
            {
                if (_entries.Count >= _options.MaximumQueued && !DropOldestAutomatic()) return ProjectAnalysisActivity.Idle;
                _entries[worktree] = entry = new Entry(ownerUserId);
            }
            var now = _time.GetUtcNow();
            var due = trigger == ProjectAnalysisTrigger.Changed ? now + _options.ChangeDebounce : now;
            // A burst of changes pushes the start out; an explicit request pulls it in.
            entry.DueAt = !entry.Pending ? due : trigger == ProjectAnalysisTrigger.Changed ? Max(entry.DueAt, due) : Min(entry.DueAt, due);
            entry.Pending = true;
            entry.Sequence = ++_sequence;
            entry.Requested |= trigger is ProjectAnalysisTrigger.Requested or ProjectAnalysisTrigger.Rerun;
            entry.Rerun |= trigger == ProjectAnalysisTrigger.Rerun;
            entry.Urgent |= trigger != ProjectAnalysisTrigger.Changed;
            if (trigger == ProjectAnalysisTrigger.Changed && entry.Running is { } running && !entry.Superseded)
            {
                entry.Superseded = true;
                // A person's request it was answering is still owed: the next analysis answers it.
                entry.Requested |= entry.RunningRequested;
                entry.Rerun |= entry.RunningRerun;
                entry.Urgent |= entry.RunningRequested;
                running.Cancel();
            }
            activity = entry.Running is null ? ProjectAnalysisActivity.Queued : ProjectAnalysisActivity.Running;
        }
        Signal();
        return activity;
    }

    internal ProjectAnalysisActivity Activity(Guid worktree)
    {
        lock (_lock)
            return !_entries.TryGetValue(worktree, out var entry) ? ProjectAnalysisActivity.Idle
                : entry.Running is not null ? ProjectAnalysisActivity.Running
                : entry.Pending ? ProjectAnalysisActivity.Queued : ProjectAnalysisActivity.Idle;
    }

    /// <summary>The account lost its authority: cancels its running analysis and drops what is queued (spec 16.3).</summary>
    internal void ForgetOwner(Guid ownerUserId)
    {
        // One critical section: cancelling the owner's running analysis lets the scheduler start the owner's next
        // queued one as soon as it settles, so every entry of the owner leaves before the lock is released.
        lock (_lock)
            foreach (var worktree in _entries.Where(item => item.Value.OwnerUserId == ownerUserId).Select(item => item.Key).ToArray())
                Forget(worktree);
    }

    /// <summary>The worktree is gone: drop its queued work and cancel a running analysis.</summary>
    internal void Forget(Guid worktree)
    {
        lock (_lock)
        {
            if (!_entries.Remove(worktree, out var entry)) return;
            entry.Pending = false;
            entry.Running?.Cancel();
        }
    }

    private bool DropOldestAutomatic()
    {
        var oldest = _entries.Where(pair => pair.Value is { Running: null, Requested: false })
            .OrderBy(pair => pair.Value.Sequence).Select(pair => (Guid?)pair.Key).FirstOrDefault();
        if (oldest is null) return false;
        _entries.Remove(oldest.Value);
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Project-diagnostics queue full; dropped the automatic request for worktree {Worktree}", oldest.Value);
        return true;
    }

    private void Signal()
    {
        lock (_lock)
            if (_signal.CurrentCount == 0) _signal.Release();
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan? wait = null;
                var started = false;
                lock (_lock)
                {
                    if (_running.Count < _options.MaximumConcurrent)
                    {
                        var now = _time.GetUtcNow();
                        (var worktree, var entry, wait) = Next(now);
                        if (entry is not null)
                        {
                            var (requested, rerun) = (entry.RunningRequested, entry.RunningRerun) = (entry.Requested, entry.Rerun);
                            entry.Pending = false;
                            entry.Requested = false;
                            entry.Rerun = false;
                            entry.Urgent = false;
                            entry.Superseded = false;
                            entry.Running = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                            entry.Running.CancelAfter(_options.AnalysisBudget);
                            _runningOwners.Add(entry.OwnerUserId);
                            _running[worktree] = RunAsync(worktree, entry, requested, rerun, stoppingToken);
                            started = true;
                        }
                    }
                }
                if (started) continue;
                try
                {
                    if (wait is { } delay) await _signal.WaitAsync(delay, stoppingToken);
                    else await _signal.WaitAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            }
        }
        finally
        {
            // Shutdown cancels every running analysis through its linked token; join them before stopping.
            Task[] running;
            lock (_lock) running = [.. _running.Values];
            await Task.WhenAll(running);
        }
    }

    // The earliest due entry that may start now (an urgent one even while its worktree is busy; none of an
    // owner that already has an analysis running), else how long until the earliest becomes due (null: wait
    // for a signal; a finishing analysis signals).
    private (Guid, Entry?, TimeSpan?) Next(DateTimeOffset now)
    {
        Entry? best = null;
        var bestKey = Guid.Empty;
        DateTimeOffset? earliest = null;
        foreach (var (key, candidate) in _entries)
        {
            if (!candidate.Pending || candidate.Running is not null || _runningOwners.Contains(candidate.OwnerUserId)) continue;
            if (!candidate.Urgent && _busy.ContainsKey(key)) continue;
            if (candidate.DueAt > now)
            {
                if (earliest is null || candidate.DueAt < earliest) earliest = candidate.DueAt;
                continue;
            }
            if (best is null || candidate.Sequence < best.Sequence)
            {
                best = candidate;
                bestKey = key;
            }
        }
        return (bestKey, best, best is null && earliest is { } due ? due - now : null);
    }

    private async Task RunAsync(Guid worktree, Entry entry, bool requested, bool rerun, CancellationToken stoppingToken)
    {
        var cancellation = entry.Running!;
        await Task.Yield(); // started under the scheduler's lock; the analysis itself runs outside it
        try
        {
            await executor.AnalyzeAsync(entry.OwnerUserId, worktree, requested, rerun, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!stoppingToken.IsCancellationRequested && !entry.Superseded && logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Project analysis of worktree {Worktree} was cancelled (removed, or over its {Budget} budget)", worktree,
                    _options.AnalysisBudget);
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Project analysis of worktree {Worktree} failed", worktree);
        }
        finally
        {
            lock (_lock)
            {
                entry.Running = null;
                if (!entry.Pending && _entries.TryGetValue(worktree, out var current) && current == entry) _entries.Remove(worktree);
                _runningOwners.Remove(entry.OwnerUserId);
                _running.Remove(worktree);
            }
            cancellation.Dispose();
            Signal();
        }
    }

    // _signal is never disposed: runs settling after shutdown still call TurnEnded, which must not throw,
    // and a SemaphoreSlim whose wait handle is never used holds no unmanaged resource.
}

/// <summary>
/// One worktree's analysis (ledger §B1/§B2): skip when the source identity was already analysed,
/// then the language servers' already-known diagnostics (never starts a server), then the pack
/// project checks, scoped to the changed files when every stored check can merge them, persisted
/// in one transaction with the recomputed summary.
/// </summary>
internal sealed class ProjectAnalysisExecutor(CodingService coding, LanguageToolService languageTools, IOwnerRuntimes owners,
    IProjectCheckRunner checks, ProjectDiagnosticsStore store, ILogger<ProjectAnalysisExecutor> logger, TimeProvider? timeProvider = null)
    : IProjectAnalysisExecutor
{
    internal static readonly TimeSpan ListingBudget = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<ProjectAnalysisOutcome> AnalyzeAsync(Guid ownerUserId, Guid conversationId, bool requested, bool rerun, CancellationToken cancellationToken)
    {
        requested |= rerun;
        try { return await AnalyzeCoreAsync(ownerUserId, conversationId, requested, rerun, cancellationToken); }
        // An automatic analysis whose Pod stopped meanwhile waits for the next turn's, as one that found it stopped does.
        catch (OwnerRuntimeUnavailableException stopped) when (!requested && stopped.Code == OwnerRuntimeUnavailableException.Stopped)
        {
            return ProjectAnalysisOutcome.Skipped;
        }
    }

    private async Task<ProjectAnalysisOutcome> AnalyzeCoreAsync(Guid ownerUserId, Guid conversationId, bool requested, bool rerun, CancellationToken cancellationToken)
    {
        var branch = await coding.Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken);
        if (branch is not { ConversationExists: true, WorktreeState: "present" }) return ProjectAnalysisOutcome.NotApplicable;
        var packs = languageTools.Applicable(await languageTools.SettingsAsync(branch.BuildRoot, cancellationToken));
        if (packs.Count == 0)
        {
            await store.DeleteAsync(ownerUserId, conversationId, cancellationToken);
            return ProjectAnalysisOutcome.NotApplicable;
        }
        var packsKey = PacksKey(packs);
        var state = await store.LoadStateAsync(ownerUserId, conversationId, cancellationToken);
        // The cheap check, without git: an automatic request for the tree Harness last recorded,
        // already attempted with these packs, does nothing.
        if (!requested && state.Attempted is { } attempted && attempted.Tree == state.LatestCheckpointTree && state.PacksKey == packsKey)
            return ProjectAnalysisOutcome.Skipped;
        // Only a person's request starts a Pod for this. An automatic analysis waits for the next turn's, and every runtime call it
        // makes is passive (git through TryRunning, language calls through AcquireIfRunning), so a Pod that idle-stops while it runs
        // stays stopped.
        if (!requested && owners.TryRunning(ownerUserId) is null) return ProjectAnalysisOutcome.Skipped;
        var started = Stopwatch.GetTimestamp();
        var worktree = coding.Worktree(branch) with { Passive = !requested };
        var tree = await coding.CaptureAsync(worktree, cancellationToken);
        var head = await coding.Engine.HeadAsync(worktree.Root, cancellationToken);
        var identity = new ProjectSourceIdentity(head, tree.TreeSha, await coding.Engine.TreeOfAsync(worktree.Root, head, cancellationToken) != tree.TreeSha);
        if (!rerun && state.Attempted == identity && state.PacksKey == packsKey && (!requested || state.Complete))
            return ProjectAnalysisOutcome.Skipped;
        // The owner's Re-run is never scoped to changed paths: it is asked for exactly when the files did not change.
        var changed = rerun ? null : await ChangedPathsAsync(worktree, state, packsKey, identity, cancellationToken);
        var outcomes = new List<CheckOutcome>();
        // Cheap source first: what the running language servers already hold for this root.
        var serverRoot = ExecRootDescriptor.Worktree(branch.OwnerUserId, branch.AgentId, branch.ProjectId, branch.ConversationId, branch.Mode);
        foreach (var pack in packs)
        {
            var listed = Stopwatch.GetTimestamp();
            LanguageDiagnosticsReply? reply = null;
            string? failure = null;
            try
            {
                await using var lease = requested
                    ? await owners.AcquireAsync(ownerUserId, OwnerRuntimePurpose.Language, cancellationToken)
                    : await owners.AcquireIfRunningAsync(ownerUserId, OwnerRuntimePurpose.Language, cancellationToken);
                reply = await lease.Runtime.PostLanguageRuntimeAsync<LanguageDiagnosticsReply>("v1/language/diagnostics",
                    new LanguageDiagnosticsRequest(serverRoot, new LanguagePackReference(pack.Id, pack.Version), null, true, 0),
                    ListingBudget, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OwnerRuntimeUnavailableException stopped) when (!requested && stopped.Code == OwnerRuntimeUnavailableException.Stopped) { throw; }
            catch (Exception exception) when (exception is NotSupportedException or HttpRequestException or TimeoutException
                                              or InvalidOperationException or System.Text.Json.JsonException or IOException
                                              or OperationCanceledException or OwnerRuntimeUnavailableException)
            {
                failure = "The execution runtime's language service is unavailable: " + TextBounds.BoundDiagnostic(exception.Message, 300);
            }
            if (ProjectCheckReplies.FromLanguageServer(pack.Id, reply, failure, (long)Stopwatch.GetElapsedTime(listed).TotalMilliseconds) is { } outcome)
                outcomes.Add(outcome);
        }
        // Project checks run under the worktree's read-only (plan) descriptor.
        var checkRoot = ExecRootDescriptor.Worktree(branch.OwnerUserId, branch.AgentId, branch.ProjectId, branch.ConversationId, CodingMode.Plan);
        if (!requested) checkRoot = checkRoot.IfRunning();
        var packIds = packs.Select(pack => pack.Id).ToArray();
        var reportedAll = false;
        var answered = false;
        try
        {
            var reply = await checks.RunAsync(checkRoot, packIds, changed, cancellationToken);
            var problem = ValidateReply(reply, packIds);
            if (problem is null)
            {
                foreach (var result in reply.Packs)
                    outcomes.AddRange(result.Check.Length == 0
                        // A whole pack that could not run: each of its checks keeps its stored results, labelled.
                        ? Unavailable(state, packs.Where(pack => pack.Id == result.Pack),
                            result.Status is "failed" or "timeout" ? result.Status : "unavailable",
                            result.Message is { Length: > 0 } reason ? reason : "The pack's project checks could not run.")
                        : [ProjectCheckReplies.Validate(result, changed is not null)]);
                reportedAll = changed is null;
                answered = true;
            }
            else outcomes.AddRange(Unavailable(state, packs, "unavailable", "The project-check reply broke its contract: " + problem));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Project checks of worktree {Worktree} failed", conversationId);
            outcomes.AddRange(Unavailable(state, packs, "unavailable", "Project checks are unavailable: " + TextBounds.BoundDiagnostic(exception.Message, 300)));
        }
        // The runner reports a stopped Pod as unavailable checks; an automatic analysis drops them rather than store them.
        if (!requested && owners.TryRunning(ownerUserId) is null) return ProjectAnalysisOutcome.Skipped;
        var complete = answered && outcomes.All(outcome => outcome.Status is "ok" or "skipped");
        var persisted = await store.PersistAsync(ownerUserId, conversationId, identity, packsKey, packIds, reportedAll, complete, state.Attempted?.Tree,
            outcomes, _time.GetUtcNow().UtcDateTime, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, state.LatestCheckpointSequence,
            cancellationToken);
        if (persisted) coding.NotifyChanged(branch.OwnerUserId, conversationId);
        return persisted ? ProjectAnalysisOutcome.Analyzed : ProjectAnalysisOutcome.NotApplicable;
    }

    // The files changed since the previous analysis, when every stored project check holds a complete
    // whole-root result of that analysis to merge them into; otherwise null (a whole-root run).
    private async Task<IReadOnlyList<string>?> ChangedPathsAsync(CodingWorktree worktree, ProjectAnalysisState state, string packsKey,
        ProjectSourceIdentity identity, CancellationToken cancellationToken)
    {
        if (state.Attempted is not { } previous || state.PacksKey != packsKey || !state.Complete || previous.Tree == identity.Tree) return null;
        var projectChecks = state.Checks.Where(check => check.Check != ProjectDiagnostics.LanguageServerCheck).ToArray();
        if (projectChecks.Length == 0 || projectChecks.Any(check => check.Status is not ("ok" or "skipped")
                || check.Coverage is not (null or ProjectDiagnosticCoverage.Root) || check.Truncated
                || check.Tree is not null && check.Tree != previous.Tree))
            return null;
        try
        {
            var paths = await coding.Engine.ChangedPathsAsync(worktree.Root, previous.Tree, identity.Tree, null, cancellationToken);
            // The runtime takes only safe root-relative paths; a name that is not one (a backslash or control character
            // in it) would have the whole request refused.
            return paths.Count is > 0 and <= ProjectDiagnostics.MaximumScopedPaths && paths.All(ProjectDiagnostics.IsRootRelativePath) ? paths : null;
        }
        catch (GitOperationException) { return null; }
    }

    private static string? ValidateReply(ProjectCheckReply reply, string[] packIds)
    {
        if (reply.Packs.Count > ProjectDiagnostics.MaximumChecksPerAnalysis) return $"more than {ProjectDiagnostics.MaximumChecksPerAnalysis} checks";
        var seen = new HashSet<(string, string)>();
        foreach (var result in reply.Packs)
        {
            if (!packIds.Contains(result.Pack, StringComparer.Ordinal)) return $"a result names pack '{TextBounds.BoundDiagnostic(result.Pack, 40)}', which was not requested";
            // An empty check id reports a whole pack that could not run.
            var wholePack = result.Check.Length == 0 && result.Status is not ("ok" or "skipped");
            if (!wholePack && (!ProjectDiagnostics.IsCheckId(result.Check) || result.Check == ProjectDiagnostics.LanguageServerCheck))
                return $"check id '{TextBounds.BoundDiagnostic(result.Check, 70)}' is not valid";
            if (!seen.Add((result.Pack, result.Check))) return $"{result.Pack}/{result.Check} is reported twice";
        }
        return null;
    }

    // Checks that did not run: each project check of the packs (declared or stored) keeps its stored
    // results, labelled with the status and reason.
    private static IEnumerable<CheckOutcome> Unavailable(ProjectAnalysisState state, IEnumerable<InstalledLanguagePack> packs, string status,
        string message) => packs.SelectMany(pack => pack.Manifest.ProjectChecks.Select(check => check.Id)
            .Union(state.Checks.Where(check => check.Pack == pack.Id && check.Check != ProjectDiagnostics.LanguageServerCheck)
                .Select(check => check.Check), StringComparer.Ordinal)
            .Select(check => new CheckOutcome(pack.Id, check, status, TextBounds.BoundDiagnostic(message, CodingSchema.MaximumDiagnosticMessageLength), 0, null)));

    /// <summary>The applicable pack set (id, version, manifest digest): a change re-analyses an unchanged tree.</summary>
    internal static string PacksKey(IEnumerable<InstalledLanguagePack> packs)
    {
        var text = string.Concat(packs.OrderBy(pack => pack.Id, StringComparer.Ordinal)
            .Select(pack => $"{pack.Id}\0{pack.Version}\0{pack.Manifest.Sha256}\n"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
