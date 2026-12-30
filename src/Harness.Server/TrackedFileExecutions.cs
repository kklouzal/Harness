using System.Diagnostics;
using System.Globalization;

internal sealed record ExecFileFence(Guid RuntimeInstanceId, long Generation);

/// <summary>The place of a request among those the server issued to this generation: later requests have higher numbers.</summary>
internal readonly record struct ExecRequestNumber(long Generation, long Value)
{
    internal const string Header = "X-Harness-Request-Number";

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Generation}/{Value}");

    /// <summary>The number a request carries, or null from a server that does not number its requests.</summary>
    internal static ExecRequestNumber? Read(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue(Header, out var values)) return null;
        var parts = values.ToString().Split('/');
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? new(generation, value)
            : throw new ArgumentException($"{Header} must be a generation and a number.");
    }
}

internal sealed record ExecFileRuntimeState(ExecFileFence Fence, bool Resetting, int Occupied, int Retained, int Capacity);
internal sealed record ForegroundExecutionScope(Guid AgentId, Guid RunId)
{
    internal const string ClosedCommandError = "Foreground execution scope is closed; no command was dispatched.";
    internal const string BusyCommandError =
        "The execution environment is already running as many foreground commands as it can; no command was dispatched. Run it again when others have finished.";
    internal const string ExhaustedCommandError =
        "Execution tracking capacity is exhausted; no command was dispatched. A controlled fenced recovery is required.";
    internal const string LateCommandError =
        "The request reached the execution environment too late to rule out a duplicate; no command was dispatched. Run it again if it is still needed.";

    /// <summary>The refusals that prove a foreground command never started.</summary>
    internal static bool ProvesNotDispatched(string? error) =>
        error is ClosedCommandError or BusyCommandError or ExhaustedCommandError or LateCommandError;
}
internal sealed record ExecFileControlRequest(ExecFileFence Fence, Guid? ExecutionId = null);
internal sealed record ExecFileControlResult(ExecFileFence Fence, bool SettlementConfirmed, Guid? ExecutionId = null, string? Error = null,
    bool PendingLiveOwner = false);
/// <summary>Turns a running foreground command into a background job. The IDs give its log directory; the limit counts from the command's start.</summary>
internal sealed record ExecFileMoveRequest(ExecFileFence Fence, Guid ExecutionId, Guid AgentId, Guid RunId, Guid ConversationId, int TimeoutSeconds);
internal sealed record ExecFileMoveResult(ExecFileFence Fence, Guid ExecutionId, string Outcome, string? Error = null)
{
    internal const string Moved = "moved";
    /// <summary>It ended, timed out or was being stopped first; the original request brings its result.</summary>
    internal const string NotRunning = "not_running";
    /// <summary>The command goes on in the foreground.</summary>
    internal const string Refused = "refused";
}
internal sealed class ForegroundScopePendingException() : InvalidOperationException(
    "Foreground work is still owned and pending; no settlement is being claimed.");

// One authenticated server owns this generation and numbers its requests as it
// issues them. A late dispatch or a duplicate must not recreate a dispatched or
// cancelled command, so an ID or closed run is forgotten only once every request
// issued up to the one that recorded it is refused by number: a full registry
// first refuses all but the newest half of its capacity in requests, then drops
// the settled records only refused requests could repeat. Unsettled commands and
// records of unnumbered requests stay until a reset.
// Reset fences old requests before cancellation/join and reopens only on proof.
internal sealed class TrackedFileExecutionRegistry(Guid instanceId, int capacity = 65_536, int activeCapacity = 32) : IAsyncDisposable
{
    // The foreground allowance matches the declared maximum run-worker count;
    // parallel waves share it and reject explicitly before any process starts.
    internal const int ForegroundCapacity = 64;
    internal const int MaximumOccupied = 32 + ForegroundCapacity;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    // Each closed run with the number of the request that closed it.
    private readonly Dictionary<ForegroundExecutionScope, long> _closedForegroundScopes = [];
    private long _latestRequest;
    private long _oldestAdmittedRequest;
    private long _generation;
    private bool _resetting;
    private Task<ExecFileControlResult>? _reset;
    private bool _disposed;
    private int _occupied;
    private int _foregroundOccupied;
    private readonly int _capacity = capacity is > 0 and <= 65_536 ? capacity
        : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly int _activeCapacity = activeCapacity is > 0 and <= 32 && activeCapacity <= capacity ? activeCapacity
        : throw new ArgumentOutOfRangeException(nameof(activeCapacity));
    private static readonly TimeSpan JoinDeadline = TimeSpan.FromSeconds(20);

    internal ExecFileRuntimeState State()
    {
        lock (_gate) return new(Fence(), _resetting, _occupied, _entries.Count, _capacity);
    }

    private ExecFileFence Fence() => new(instanceId, _generation);
    private void Validate(ExecFileFence fence)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (fence.RuntimeInstanceId != instanceId || fence.Generation != _generation)
            throw new InvalidOperationException("Background execution runtime/generation fence is stale; no dispatch or cleanup was performed.");
    }

    // A number of another generation (a late close from an earlier server) says nothing about the order of this one's requests.
    private long? ObserveRequestLocked(ExecRequestNumber? request)
    {
        if (request is not { } number || number.Generation != _generation) return null;
        _latestRequest = Math.Max(_latestRequest, number.Value);
        return number.Value;
    }

    // The number to record; what has none is never dropped.
    private long AdmitRequestLocked(ExecRequestNumber? request)
    {
        var number = ObserveRequestLocked(request);
        if ((number ?? 0) < _oldestAdmittedRequest) throw new InvalidOperationException(ForegroundExecutionScope.LateCommandError);
        return number ?? long.MaxValue;
    }

    // Each numbered request records at most one ID, so this makes the older half of a full registry droppable.
    private void RefuseOlderRequestsLocked() =>
        _oldestAdmittedRequest = Math.Max(_oldestAdmittedRequest, _latestRequest - _capacity / 2);

    // Frees the last slot rather than waiting for a refusal, so a registry reported full is one that cannot be freed.
    private bool HasRoomLocked()
    {
        if (_entries.Count >= _capacity - 1)
        {
            RefuseOlderRequestsLocked();
            foreach (var (id, entry) in _entries)
                if (entry.Request < _oldestAdmittedRequest && entry.Settled && entry.Completion.Task.IsCompleted && TryRetire(entry))
                    _entries.Remove(id);
        }
        return _entries.Count < _capacity;
    }

    // A proof file that cannot be removed keeps its entry, whose cleanup is then tried again.
    private static bool TryRetire(Entry entry)
    {
        try { entry.Dispose(); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    // Interactive starts share the foreground run/generation authority. Their
    // manager holds its admission lock across this check and start registration;
    // close takes that lock after fencing, then joins every registered start.
    // Only a start brings its number: a browser action's own dispatch below carries that.
    internal void ValidateForegroundScope(ExecFileFence fence, Guid agentId, Guid runId, ExecRequestNumber? request = null)
    {
        lock (_gate)
        {
            Validate(fence);
            if (_resetting)
                throw new InvalidOperationException("Execution recovery is in progress; interactive dispatch is closed.");
            if (request is not null) _ = AdmitRequestLocked(request);
            var scope = new ForegroundExecutionScope(agentId, runId);
            if (agentId == Guid.Empty || runId == Guid.Empty)
                throw new ArgumentException("Foreground execution requires an agent/run scope.");
            if (_closedForegroundScopes.ContainsKey(scope))
                throw new InvalidOperationException("Foreground execution scope is closed; no interactive command was dispatched.");
        }
    }

    internal void FenceForegroundScope(Guid agentId, Guid runId, ExecRequestNumber? request = null)
    {
        lock (_gate) FenceForegroundScopeLocked(new(agentId, runId), request);
    }

    private void FenceForegroundScopeLocked(ForegroundExecutionScope scope, ExecRequestNumber? request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (scope.AgentId == Guid.Empty || scope.RunId == Guid.Empty)
            throw new ArgumentException("Foreground cleanup requires an agent/run scope.");
        var number = ObserveRequestLocked(request) ?? long.MaxValue;
        if (!_closedForegroundScopes.ContainsKey(scope) && _closedForegroundScopes.Count >= _capacity)
        {
            RefuseOlderRequestsLocked();
            foreach (var (closed, closedBy) in _closedForegroundScopes)
                if (closedBy < _oldestAdmittedRequest) _closedForegroundScopes.Remove(closed);
            if (_closedForegroundScopes.Count >= _capacity)
                throw new InvalidOperationException("Foreground close fences are exhausted; controlled runtime recovery is required.");
        }
        _closedForegroundScopes[scope] = Math.Max(number, _closedForegroundScopes.GetValueOrDefault(scope));
    }

    internal Task<ExecFileResult> DispatchAsync(
        ExecFileFence fence, Guid executionId,
        Func<FileProcessOwner, CancellationToken, Task<ExecFileResult>> execute,
        CancellationToken runtimeLifetime, ForegroundExecutionScope? scope = null,
        CancellationToken caller = default, Task? externalSettlement = null,
        Func<bool>? externalPendingLive = null, Func<Task>? externalRetry = null, ExecRequestNumber? request = null,
        MovableExecution? movable = null)
    {
        Entry entry;
        lock (_gate)
        {
            Validate(fence);
            if (_resetting) throw new InvalidOperationException("Background execution recovery is in progress; dispatch is closed.");
            var number = AdmitRequestLocked(request);
            if (executionId == Guid.Empty) throw new ArgumentException("A background execution ID is required.");
            if (scope is not null && (scope.AgentId == Guid.Empty || scope.RunId == Guid.Empty))
                throw new ArgumentException("Foreground execution requires an agent/run scope.");
            if (scope is not null && _closedForegroundScopes.ContainsKey(scope))
                throw new InvalidOperationException(ForegroundExecutionScope.ClosedCommandError);
            if (_entries.TryGetValue(executionId, out var previous))
            {
                if (previous.CancelledBeforeDispatch) return previous.Completion.Task;
                throw new InvalidOperationException("Background execution ID was already registered; command was not replayed.");
            }
            if (scope is not null && _foregroundOccupied >= ForegroundCapacity)
                throw new InvalidOperationException(ForegroundExecutionScope.BusyCommandError);
            if (!HasRoomLocked() || scope is null && _occupied - _foregroundOccupied >= _activeCapacity)
                throw new InvalidOperationException(ForegroundExecutionScope.ExhaustedCommandError);
            entry = new(executionId, fence.Generation, number, runtimeLifetime, scope, caller) { Movable = movable };
            if (externalSettlement is not null)
                entry.Process.BindExternalSettlement(externalSettlement, externalPendingLive, externalRetry);
            else if (externalPendingLive is not null || externalRetry is not null)
            {
                entry.Dispose();
                throw new ArgumentException("External work requires a positive settlement task before registration.");
            }
            _entries.Add(executionId, entry);
            _occupied++;
            if (scope is not null) _foregroundOccupied++;
        }
        // The entry owns and joins this task through Completion, even if the HTTP
        // caller disconnects. Caller cancellation requests cleanup; it never
        // releases the owned entry or substitutes for process-settlement proof.
        _ = RunOwnedAsync(entry, execute);
        return entry.Completion.Task;
    }

    private async Task RunOwnedAsync(Entry entry, Func<FileProcessOwner, CancellationToken, Task<ExecFileResult>> execute)
    {
        ExecFileResult result;
        try { result = await execute(entry.Process, entry.Cancellation.Token); }
        catch (OperationCanceledException)
        {
            result = new("cancelled", null, "Background command cancellation requested.", 0, 0);
        }
        catch (Exception exception)
        {
            result = new("execution_failed", null, TextBounds.BoundDiagnostic(exception.Message, 1000), 0, 0);
        }
        if (entry.Movable is { } movable) await movable.EndAsync();
        var settled = entry.Process.ConfirmSettlement();
        lock (_gate)
        {
            if (settled && !entry.Settled) SettleLocked(entry);
        }
        if (settled)
        {
            try { entry.Process.Dispose(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                result = result with
                {
                    Status = "execution_failed",
                    ExitCode = null,
                    Error = TextBounds.BoundDiagnostic($"Command completed ({result.Status}, exit {result.ExitCode}); process settlement is confirmed, but proof artifact cleanup failed. Retry cleanup or controlled runtime recovery; do not replay the command.", 1000)
                };
            }
        }
        entry.Completion.TrySetResult(result with
        {
            ProcessSettlementConfirmed = settled,
            Fence = new(instanceId, entry.Generation),
            ExecutionId = entry.Id
        });
    }

    /// <summary>
    /// Takes a running command out of its run's scope, so closing the run no longer ends it, and gives it a background job's
    /// limit and log files. The caller of its dispatch keeps owning the request. Doing it again changes nothing.
    /// </summary>
    internal async Task<ExecFileMoveResult> MoveToBackgroundAsync(ExecFileMoveRequest move, CancellationToken token, ExecRequestNumber? request = null)
    {
        Entry? entry;
        lock (_gate)
        {
            Validate(move.Fence);
            _ = ObserveRequestLocked(request);
            _entries.TryGetValue(move.ExecutionId, out entry);
        }
        if (entry?.Movable is not { } movable || entry.Scope is { } scope && scope != new ForegroundExecutionScope(move.AgentId, move.RunId))
            return new(move.Fence, move.ExecutionId, ExecFileMoveResult.NotRunning);
        var (outcome, error) = await movable.MoveAsync(ExecJobStore.JobOutputDirectory(move.ConversationId, move.ExecutionId),
            () => CommitMove(entry, movable, TimeSpan.FromSeconds(move.TimeoutSeconds)), token);
        return new(move.Fence, move.ExecutionId, outcome, error);
    }

    // The one point where the command changes hands: a close of its run comes either before it and wins, or after it and no
    // longer finds the command in its scope.
    private (string Outcome, string? Error) CommitMove(Entry entry, MovableExecution movable, TimeSpan limit)
    {
        lock (_gate)
        {
            if (_disposed || _resetting || entry.Settled || entry.Scope is not { } scope || _closedForegroundScopes.ContainsKey(scope)
                || entry.Cancellation.Token.IsCancellationRequested)
                return (ExecFileMoveResult.NotRunning, null);
            if (_occupied - _foregroundOccupied >= _activeCapacity)
                return (ExecFileMoveResult.Refused, "The execution environment is already running as many background commands as it can.");
            if (!movable.TrySetLimit(limit)) return (ExecFileMoveResult.NotRunning, null);
            entry.Scope = null;
            _foregroundOccupied--;
            return (ExecFileMoveResult.Moved, null);
        }
    }

    internal async Task<ExecFileControlResult> CancelAndJoinAsync(ExecFileFence fence, Guid executionId, CancellationToken token,
        ExecRequestNumber? request = null)
    {
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (fence.RuntimeInstanceId != instanceId || fence.Generation < 0 || fence.Generation > _generation)
                throw new InvalidOperationException("Background cleanup runtime/generation fence is invalid.");
            if (executionId == Guid.Empty) throw new ArgumentException("A background execution ID is required.");
            if (!_entries.TryGetValue(executionId, out entry!))
            {
                if (_resetting)
                    return new(fence, false, executionId, "Recovery is still draining; no cancellation reservation or settlement is being acknowledged.");
                if (fence.Generation < _generation && !_resetting)
                    return new(fence, true, executionId); // Successful reset joined this entire fenced-out generation.
                if (fence.Generation != _generation)
                    return new(fence, false, executionId, "Prior-generation recovery is still draining; absence is not proof.");
                // Never dispatched, or settled and forgotten. Its dispatch was issued before this cancellation, so the
                // reservation outlasts every request that could still bring it.
                var number = ObserveRequestLocked(request) ?? long.MaxValue;
                if (!HasRoomLocked())
                    return new(fence, false, executionId, "Tracking capacity cannot retain a cancellation fence; no settlement is being claimed.");
                entry = new(executionId, fence.Generation, number, CancellationToken.None) { Settled = true, CancelledBeforeDispatch = true };
                entry.Completion.TrySetResult(new("cancelled", null, "Cancelled before dispatch; ID remains fenced.", 0, 0, true, fence, executionId));
                _entries.Add(executionId, entry);
            }
            else if (entry.Generation != fence.Generation)
                throw new InvalidOperationException("Background cleanup ID belongs to another generation.");
        }
        var cancellationError = entry.RequestCancellation();
        try { await entry.Completion.Task.WaitAsync(JoinDeadline, token); }
        catch (TimeoutException)
        {
            return new(fence, false, executionId,
            cancellationError ?? "Cancellation is still draining; the execution lease remains held.",
            PendingLiveOwner: cancellationError is null && entry.Process.HasPendingExternalSettlement);
        }
        if (!entry.Settled)
        {
            try { await entry.Process.RetryCleanupAsync().WaitAsync(JoinDeadline, token); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new(fence, false, executionId, cancellationError ?? TextBounds.BoundDiagnostic(exception.Message, 1000),
                PendingLiveOwner: cancellationError is null && exception is TimeoutException && entry.Process.HasPendingExternalSettlement);
            }
            lock (_gate)
            {
                if (!entry.Settled && entry.Process.ConfirmSettlement()) SettleLocked(entry);
            }
        }
        if (entry.Settled)
        {
            try { entry.Process.Dispose(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            { cancellationError = "Process settlement is confirmed, but proof artifact cleanup remains unavailable; controlled recovery is required. No command was replayed."; }
        }
        return new(fence, entry.Settled, executionId,
            entry.Settled ? cancellationError : "Owned process settlement is unconfirmed; lease remains quarantined. Controlled isolated-runtime restart/recovery is required.");
    }

    private void SettleLocked(Entry entry)
    {
        entry.Settled = true;
        _occupied--;
        if (entry.Scope is not null) _foregroundOccupied--;
    }

    private void ConfirmCompletedEntries(Entry[] entries)
    {
        lock (_gate)
            foreach (var entry in entries)
                if (!entry.Settled && entry.Completion.Task.IsCompletedSuccessfully && entry.Process.ConfirmSettlement())
                    SettleLocked(entry);
    }

    internal async Task<int> CloseForegroundScopeAsync(Guid agentId, Guid runId, CancellationToken token, ExecRequestNumber? request = null)
    {
        var scope = new ForegroundExecutionScope(agentId, runId);
        (Guid Id, ExecFileFence Fence)[] targets;
        lock (_gate)
        {
            // Fence late RPC arrival BEFORE joining existing commands. The same
            // lock orders registration and this irreversible run closure.
            FenceForegroundScopeLocked(scope, request);
            targets = _entries.Values.Where(entry => entry.Scope == scope)
                .Select(entry => (entry.Id, new ExecFileFence(instanceId, entry.Generation))).ToArray();
        }
        await JoinForegroundAsync(targets, token, request);
        return targets.Length;
    }

    internal async Task<int> CloseAllForegroundAsync(CancellationToken token)
    {
        (Guid Id, ExecFileFence Fence)[] targets;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var scopes = _entries.Values.Where(entry => entry.Scope is not null).Select(entry => entry.Scope!).Distinct().ToArray();
            if (scopes.Count(scope => !_closedForegroundScopes.ContainsKey(scope)) > _capacity - _closedForegroundScopes.Count)
                throw new InvalidOperationException("Foreground close fences are exhausted; controlled runtime recovery is required.");
            foreach (var scope in scopes) _closedForegroundScopes[scope] = long.MaxValue;
            targets = _entries.Values.Where(entry => entry.Scope is not null)
                .Select(entry => (entry.Id, new ExecFileFence(instanceId, entry.Generation))).ToArray();
        }
        // Startup's generation reset additionally fences every old delayed RPC.
        // Run/job dispatch waits for both recovery halves before starting work.
        await JoinForegroundAsync(targets, token);
        return targets.Length;
    }

    private async Task JoinForegroundAsync((Guid Id, ExecFileFence Fence)[] targets, CancellationToken token, ExecRequestNumber? request = null)
    {
        var joined = await Task.WhenAll(targets.Select(target => CancelAndJoinAsync(target.Fence, target.Id, token, request)));
        if (joined.Any(result => !result.SettlementConfirmed)
            && joined.All(result => result.SettlementConfirmed && result.Error is null
                || !result.SettlementConfirmed && result.PendingLiveOwner))
            throw new ForegroundScopePendingException();
        if (joined.Any(result => !result.SettlementConfirmed || result.Error is not null))
            throw new InvalidOperationException("Foreground process settlement is unconfirmed; run scope remains closed and quarantined. No command was replayed.");
    }

    internal Task<ExecFileControlResult> ResetAsync(ExecFileFence expected, CancellationToken token)
    {
        Task<ExecFileControlResult> reset;
        lock (_gate)
        {
            Validate(expected);
            if (_resetting && _reset is { IsCompleted: false })
                reset = _reset;
            else
            {
                _resetting = true;
                _generation = checked(_generation + 1);
                var entries = _entries.Values.ToArray();
                reset = _reset = ResetOwnedAsync(entries, Fence());
            }
        }
        return reset.WaitAsync(token);
    }

    private async Task<ExecFileControlResult> ResetOwnedAsync(Entry[] entries, ExecFileFence fence)
    {
        // Start outside the monitor: cancellation callbacks must not reenter it.
        await Task.Yield();
        string? cancellationError = null;
        foreach (var entry in entries.Where(entry => !entry.Settled))
        {
            var error = entry.RequestCancellation();
            cancellationError ??= error;
        }
        try
        {
            await Task.WhenAll(entries.Select(entry => entry.Completion.Task)).WaitAsync(JoinDeadline);
            foreach (var entry in entries.Where(entry => !entry.Settled))
            {
                await entry.Process.RetryCleanupAsync().WaitAsync(JoinDeadline);
                lock (_gate)
                    if (!entry.Settled && entry.Completion.Task.IsCompletedSuccessfully && entry.Process.ConfirmSettlement())
                        SettleLocked(entry);
            }
        }
        catch (Exception exception)
        {
            ConfirmCompletedEntries(entries);
            return new(fence, false, Error: TextBounds.BoundDiagnostic(cancellationError is null
                ? exception.Message : cancellationError + " " + exception.Message, 1000),
            PendingLiveOwner: cancellationError is null && exception is TimeoutException
                && entries.Any(entry => !entry.Settled)
                && entries.Where(entry => !entry.Settled).All(entry => entry.Process.HasPendingExternalSettlement));
        }
        lock (_gate)
        {
            if (entries.Any(entry => !entry.Settled && !entry.Process.ConfirmSettlement()))
                return new(fence, false, Error: "Background recovery could not confirm owned process settlement; dispatch remains closed.");
            try { foreach (var entry in entries) entry.Dispose(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new(fence, false, Error: "Owned processes are settled, but runtime proof artifact cleanup failed; recovery remains closed and can be retried. No command was replayed.");
            }
            _entries.Clear();
            _closedForegroundScopes.Clear();
            _latestRequest = _oldestAdmittedRequest = 0;
            _occupied = 0;
            _foregroundOccupied = 0;
            _resetting = false;
            _reset = null;
        }
        return new(fence, true, Error: cancellationError);
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_gate) { _disposed = true; _resetting = true; entries = _entries.Values.ToArray(); }
        foreach (var entry in entries.Where(entry => !entry.Settled)) entry.RequestCancellation();
        await Task.WhenAll(entries.Select(entry => entry.Completion.Task)).WaitAsync(JoinDeadline);
        foreach (var entry in entries.Where(entry => !entry.Settled))
        {
            await entry.Process.RetryCleanupAsync().WaitAsync(JoinDeadline);
            if (!entry.Process.ConfirmSettlement())
                throw new InvalidOperationException("Execution registry disposal could not confirm all owned children stopped; ownership is retained.");
        }
        lock (_gate)
        {
            foreach (var entry in entries)
                if (!entry.Settled) SettleLocked(entry);
        }
        foreach (var entry in entries) entry.Dispose();
    }

    private sealed class Entry(Guid id, long generation, long request, CancellationToken lifetime,
        ForegroundExecutionScope? scope = null, CancellationToken caller = default) : IDisposable
    {
        internal readonly Guid Id = id;
        internal readonly long Generation = generation;
        internal readonly long Request = request;
        internal readonly OwnedCancellationSignal Cancellation = new(lifetime, caller);
        // Under the registry's gate. A command moved to the background leaves its scope.
        internal ForegroundExecutionScope? Scope = scope;
        internal MovableExecution? Movable { get; init; }
        internal readonly TaskCompletionSource<ExecFileResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly FileProcessOwner Process = new();
        internal volatile bool Settled;
        internal bool CancelledBeforeDispatch;
        internal string? RequestCancellation()
        {
            try { Cancellation.Cancel(); return null; }
            catch (ObjectDisposedException) when (Settled || Process.ConfirmSettlement()) { return null; }
            catch (Exception exception) when (exception is AggregateException or ObjectDisposedException)
            { return "A runtime cancellation callback failed; settlement must still be confirmed by owned-process join."; }
        }
        public void Dispose() { Process.Dispose(); Cancellation.Dispose(); }
    }
}

// Proof files are outside Landlock's writable workspace. The launcher opens the
// descriptor before confinement and closes the inherited copy in its child.
// Only its supervisor can write the confirmation byte; user stdout/stderr and
// command exit codes are never interpreted as proof.
internal sealed class FileProcessOwner : IDisposable
{
    internal const string ProofRoot = "/run/harness-exec/process-proofs";
    internal const int MaximumPreviousProofs = 65_536;

    // Caller must establish a fresh PID1 namespace lifetime BEFORE this runs,
    // and must not admit any new execution until it succeeds. These files are
    // reconstructable prior-lifetime cache, never proof for a live owner.
    internal static int InitializeProofRoot(string root = ProofRoot, int maximumPreviousProofs = MaximumPreviousProofs)
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Native process proof initialization requires Linux.");
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("An absolute owned proof root is required.", nameof(root));
        if (maximumPreviousProofs is < 1 or > MaximumPreviousProofs)
            throw new ArgumentOutOfRangeException(nameof(maximumPreviousProofs));
        var directory = new DirectoryInfo(root);
        if (directory.LinkTarget is not null)
            throw new IOException("Process proof root cannot be a symbolic link.");
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var descriptor = WorkspaceFileSystem.OpenDirectory(root, ".");
        using var owned = new WorkspaceFileSystem.DirectoryHandle(descriptor, ".");
        var descriptorPath = $"/proc/self/fd/{descriptor.DangerousGetHandle().ToInt32()}";
        File.SetUnixFileMode(descriptorPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var names = new List<string>();
        // Validate the whole bounded set BEFORE removing anything. All later
        // reads/unlinks stay fd-relative to this verified, pinned directory.
        foreach (var entry in new DirectoryInfo(descriptorPath).EnumerateFileSystemInfos())
        {
            if (names.Count >= maximumPreviousProofs)
                throw new IOException("Prior process proof cache exceeds its startup bound; inspect the isolated control volume.");
            if (entry.Name.Length != 32 || entry.Name.Any(value => value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                || (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Prior process proof cache contains an unexpected entry; no cache files were removed.");
            using var file = owned.OpenFileForRead(entry.Name);
            if (file.Length is < 0 or > 1 || file.Length == 1 && file.ReadByte() is not (0 or 1))
                throw new IOException("Prior process proof cache contains invalid proof data; no cache files were removed.");
            names.Add(entry.Name);
        }
        foreach (var name in names) owned.TryDeleteFile(name);
        return names.Count;
    }

    private readonly object _gate = new();
    private Process? _process;
    private string? _proofPath;
    private bool _started;
    private bool _starting;
    private bool _trusted;
    private bool _disposed;
    private bool _settlementConfirmed;
    private Task? _cleanup;
    private Task? _externalSettlement;
    private Func<bool>? _externalPendingLive;
    private Func<Task>? _externalRetry;

    // Registry registration binds this before its callback can admit effects.
    // A successful task is an explicit external-owner proof, never just an
    // observed callback result, cancellation or absence of a local Process.
    internal void BindExternalSettlement(Task settlement, Func<bool>? pendingLive, Func<Task>? retry)
    {
        ArgumentNullException.ThrowIfNull(settlement);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_externalSettlement is not null || _process is not null || _starting || _started)
                throw new InvalidOperationException("Process ownership cannot be reused for external work.");
            _settlementConfirmed = false;
            _externalSettlement = settlement;
            _externalPendingLive = pendingLive;
            _externalRetry = retry;
        }
    }

    internal bool HasPendingExternalSettlement
    {
        get
        {
            Task? settlement;
            Func<bool>? pending;
            lock (_gate) { settlement = _externalSettlement; pending = _externalPendingLive; }
            // The owner predicate is invoked outside this monitor: it may take
            // its own admission lock, but never supplies positive settlement.
            return settlement is { IsCompleted: false } && pending?.Invoke() == true;
        }
    }

    internal string? Prepare(Process process, bool trusted)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is not null || _externalSettlement is not null) throw new InvalidOperationException("Process ownership cannot be reused.");
            _process = process;
            _trusted = trusted;
            if (!trusted) return null;
            if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Tracked native execution requires Linux.");
            return _proofPath = $"{ProofRoot}/{Guid.NewGuid():N}";
        }
    }

    /// <summary>
    /// Starts the prepared process. A start that throws (no process IDs left, a missing directory) settles this owner when no
    /// child got an ID, because then nothing ran. With an ID the child exists and still has to be stopped.
    /// </summary>
    internal bool Start()
    {
        Process process;
        lock (_gate) process = _process ?? throw new InvalidOperationException("No process was prepared to start.");
        Starting();
        var started = false;
        try { return started = process.Start(); }
        catch { started = HasChild(process); throw; }
        finally { Started(started); }
    }

    private static bool HasChild(Process process)
    {
        try { return process.Id > 0; }
        catch (InvalidOperationException) { return false; }
    }

    internal void Starting()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_externalSettlement is not null) throw new InvalidOperationException("External work cannot start an unrelated process owner.");
            if (_starting || _started) throw new InvalidOperationException("Process start ownership is already active.");
            _settlementConfirmed = false;
            _starting = true;
        }
    }
    internal void Started(bool started)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_externalSettlement is not null) throw new InvalidOperationException("External work cannot adopt an unrelated process.");
            _started = started;
            _starting = false;
            _settlementConfirmed = false;
        }
    }

    internal bool ConfirmSettlement()
    {
        lock (_gate) return ConfirmSettlementLocked();
    }

    private bool ConfirmSettlementLocked()
    {
        if (_settlementConfirmed) return true;
        if (_disposed) return false;
        if (_externalSettlement is not null)
            return _settlementConfirmed = _externalSettlement.IsCompletedSuccessfully;
        if (!_started) return _settlementConfirmed = !_starting;
        try
        {
            if (_process is null || !_process.HasExited) return false;
            if (!_trusted) return _settlementConfirmed = ExecTool.ProcessGroupIsEmpty(_process.Id);
            using var file = File.OpenRead(_proofPath!);
            return _settlementConfirmed = file.Length == 1 && file.ReadByte() == 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal Task RetryCleanupAsync()
    {
        lock (_gate)
        {
            if (_cleanup is { IsCompleted: false }) return _cleanup;
            if (_externalSettlement is not null)
                return _cleanup = RetryExternalAsync(_externalSettlement, _externalRetry);
            if (_disposed || _process is null || !_started || _process.HasExited) return Task.CompletedTask;
            return _cleanup = CleanupOwnedAsync(_process, _trusted);
        }
    }

    private static async Task RetryExternalAsync(Task settlement, Func<Task>? retry)
    {
        await Task.Yield();
        if (retry is not null) await retry();
        await settlement;
    }

    private static async Task CleanupOwnedAsync(Process process, bool trusted)
    {
        // Publish the joined cleanup task before any asynchronous handle use.
        await Task.Yield();
        await ExecTool.TerminateExecutionAsync(process, process.Id, trusted);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                if (_proofPath is null) return;
                File.Delete(_proofPath);
                _proofPath = null;
                return;
            }
            if (_cleanup is { IsCompleted: false })
                throw new InvalidOperationException("Process cleanup is still using its identity handle; ownership is retained.");
            if (!ConfirmSettlementLocked())
                throw new InvalidOperationException("Process ownership cannot be disposed before settlement is independently confirmed.");
            _disposed = true;
            _process?.Dispose();
            _process = null;
            _cleanup = null;
            _externalSettlement = null;
            _externalPendingLive = null;
            _externalRetry = null;
            if (_proofPath is not null)
            {
                File.Delete(_proofPath);
                _proofPath = null;
            }
        }
    }
}
