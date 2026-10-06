using System.Diagnostics;

internal sealed record ExecFileFence(Guid RuntimeInstanceId, long Generation);
internal sealed record ExecFileRuntimeState(ExecFileFence Fence, bool Resetting, int Occupied, int Retained, int Capacity);
internal sealed record ExecFileControlRequest(ExecFileFence Fence, Guid? ExecutionId = null);
internal sealed record ExecFileControlResult(ExecFileFence Fence, bool SettlementConfirmed, Guid? ExecutionId = null, string? Error = null);

// One authenticated server owns this generation. Retained IDs are never evicted:
// a late dispatch or a duplicate must not recreate an already-cancelled command.
// Reset fences old requests before cancellation/join and reopens only on proof.
internal sealed class TrackedFileExecutionRegistry(Guid instanceId, int capacity = 65_536, int activeCapacity = 32) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private long _generation;
    private bool _resetting;
    private Task<ExecFileControlResult>? _reset;
    private bool _disposed;
    private int _occupied;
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

    internal Task<ExecFileResult> DispatchAsync(
        ExecFileFence fence, Guid executionId,
        Func<FileProcessOwner, CancellationToken, Task<ExecFileResult>> execute,
        CancellationToken runtimeLifetime)
    {
        Entry entry;
        lock (_gate)
        {
            Validate(fence);
            if (_resetting) throw new InvalidOperationException("Background execution recovery is in progress; dispatch is closed.");
            if (executionId == Guid.Empty) throw new ArgumentException("A background execution ID is required.");
            if (_entries.TryGetValue(executionId, out var previous))
            {
                if (previous.CancelledBeforeDispatch) return previous.Completion.Task;
                throw new InvalidOperationException("Background execution ID was already registered; command was not replayed.");
            }
            if (_entries.Count >= _capacity || _occupied >= _activeCapacity)
                throw new InvalidOperationException("Background execution tracking capacity is exhausted; no command was dispatched. A controlled fenced recovery is required.");
            entry = new(executionId, fence.Generation, runtimeLifetime);
            _entries.Add(executionId, entry);
            _occupied++;
        }
        // The entry owns and joins this task through Completion, even if the HTTP
        // caller disconnects. RequestAborted is deliberately not its lifetime.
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
        var settled = entry.Process.ConfirmSettlement();
        lock (_gate)
        {
            if (settled && !entry.Settled) { entry.Settled = true; _occupied--; }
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

    internal async Task<ExecFileControlResult> CancelAndJoinAsync(ExecFileFence fence, Guid executionId, CancellationToken token)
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
                if (_entries.Count >= _capacity)
                    return new(fence, false, executionId, "Tracking capacity cannot retain a cancellation fence; no settlement is being claimed.");
                entry = new(executionId, fence.Generation, CancellationToken.None) { Settled = true, CancelledBeforeDispatch = true };
                entry.Completion.TrySetResult(new("cancelled", null, "Cancelled before dispatch; ID remains fenced.", 0, 0, true, fence, executionId));
                _entries.Add(executionId, entry);
            }
            else if (entry.Generation != fence.Generation)
                throw new InvalidOperationException("Background cleanup ID belongs to another generation.");
        }
        var cancellationError = entry.RequestCancellation();
        try { await entry.Completion.Task.WaitAsync(JoinDeadline, token); }
        catch (TimeoutException) { return new(fence, false, executionId, "Cancellation is still draining; the execution lease remains held."); }
        if (!entry.Settled)
        {
            try { await entry.Process.RetryCleanupAsync().WaitAsync(JoinDeadline, token); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { return new(fence, false, executionId, TextBounds.BoundDiagnostic(exception.Message, 1000)); }
            lock (_gate)
            {
                if (!entry.Settled && entry.Process.ConfirmSettlement()) { entry.Settled = true; _occupied--; }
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

    internal ExecFileControlResult Query(ExecFileFence fence, Guid executionId)
    {
        lock (_gate)
        {
            Validate(fence);
            return _entries.TryGetValue(executionId, out var entry)
                ? new(fence, entry.Settled, executionId)
                : new(fence, false, executionId, "Execution is not registered; absence alone is not settlement proof.");
        }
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
                await entry.Process.RetryCleanupAsync().WaitAsync(JoinDeadline);
        }
        catch (Exception exception)
        { return new(fence, false, Error: TextBounds.BoundDiagnostic(exception.Message, 1000)); }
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
            _occupied = 0;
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
                if (!entry.Settled) { entry.Settled = true; _occupied--; }
        }
        foreach (var entry in entries) entry.Dispose();
    }

    private sealed class Entry(Guid id, long generation, CancellationToken lifetime) : IDisposable
    {
        internal readonly Guid Id = id;
        internal readonly long Generation = generation;
        internal readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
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
    private readonly object _gate = new();
    private Process? _process;
    private string? _proofPath;
    private bool _started;
    private bool _starting;
    private bool _trusted;
    private bool _disposed;
    private bool _settlementConfirmed;
    private Task? _cleanup;

    internal string? Prepare(Process process, bool trusted)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is not null) throw new InvalidOperationException("Process ownership cannot be reused.");
            _process = process;
            _trusted = trusted;
            if (!trusted) return null;
            if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Tracked native execution requires Linux.");
            Directory.CreateDirectory(ProofRoot);
            File.SetUnixFileMode(ProofRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return _proofPath = $"{ProofRoot}/{Guid.NewGuid():N}";
        }
    }

    internal void Starting()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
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
            if (_disposed || _process is null || !_started || _process.HasExited) return Task.CompletedTask;
            return _cleanup = CleanupOwnedAsync(_process, _trusted);
        }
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
            if (_proofPath is not null)
            {
                File.Delete(_proofPath);
                _proofPath = null;
            }
        }
    }
}
