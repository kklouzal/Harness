/// <summary>A deadline that can be changed while it runs. It counts from its start, whatever the last change was.</summary>
internal sealed class ExtendableDeadline(Action expired, TimeProvider? time = null) : IDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private object? _armed;
    private long _startedAt;
    private bool _ended;

    internal TimeSpan Limit { get; private set; }
    internal bool Passed { get; private set; }

    internal void Start(TimeSpan limit)
    {
        lock (_gate)
        {
            _startedAt = _time.GetTimestamp();
            ArmLocked(limit, limit);
        }
    }

    /// <summary>False when the deadline has passed or ended, which it then stays.</summary>
    internal bool TryChange(TimeSpan limit)
    {
        lock (_gate)
        {
            if (Passed || _ended) return false;
            if (_timer is null) return true;
            ArmLocked(limit, limit - _time.GetElapsedTime(_startedAt));
            return true;
        }
    }

    // A timer that is already firing for an earlier limit finds that it is no longer the armed one.
    private void ArmLocked(TimeSpan limit, TimeSpan left)
    {
        _timer?.Dispose();
        Limit = limit;
        _armed = new object();
        _timer = _time.CreateTimer(Expire, _armed, left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void Expire(object? armed)
    {
        lock (_gate)
        {
            if (_ended || armed != _armed) return;
            Passed = true;
        }
        expired();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _ended = true;
            _timer?.Dispose();
        }
    }
}

/// <summary>
/// Who may end the request of a running command: first its run, and after a move to the background the job
/// (docs/execution.md#moving-a-running-command-to-the-background). The request itself stays open across the move.
/// </summary>
internal sealed class ForegroundRequest : IDisposable
{
    private readonly OwnedCancellationSignal _ended = new();
    private readonly ExtendableDeadline _deadline;
    private readonly Lock _gate = new();
    private CancellationToken _owner;
    private CancellationTokenRegistration _registration;
    private bool _stopped;

    internal ForegroundRequest(CancellationToken run, TimeProvider? time = null)
    {
        Token = _ended.Token;
        _deadline = new(_ended.Cancel, time);
        Follow(run);
    }

    internal CancellationToken Token { get; }
    /// <summary>The owner that stopped the command, or null.</summary>
    internal CancellationToken? OwnerStopped { get { lock (_gate) return _stopped ? _owner : null; } }
    internal bool DeadlinePassed => _deadline.Passed;

    internal void StartDeadline(TimeSpan budget) => _deadline.Start(budget);

    /// <summary>False when the run already stopped the command or the deadline passed. Nothing has changed hands then.</summary>
    internal bool TryMoveTo(CancellationToken job, TimeSpan budget)
    {
        CancellationTokenRegistration run;
        lock (_gate)
        {
            if (_stopped || !_deadline.TryChange(budget)) return false;
            _owner = job;
            run = _registration;
        }
        run.Unregister();
        Follow(job);
        return true;
    }

    private void Follow(CancellationToken owner)
    {
        lock (_gate) _owner = owner;
        var registration = owner.Register(() =>
        {
            // The run's stop does not reach a command that has moved on.
            lock (_gate)
            {
                if (owner != _owner) return;
                _stopped = true;
            }
            _ended.Cancel();
        });
        lock (_gate) _registration = registration;
    }

    public void Dispose()
    {
        _deadline.Dispose();
        _registration.Dispose();
        _ended.Dispose();
    }
}

/// <summary>
/// A running foreground command's deadline and output, and what turns it into a background job without a restart
/// (docs/execution.md#moving-a-running-command-to-the-background). Its end and its move exclude each other: a move that
/// comes after the end changes nothing, and an end that comes after the move is the job's.
/// </summary>
internal sealed class MovableExecution : IDisposable
{
    // Never disposed: a late move may still ask here after the command's owner is done, and it holds no wait handle.
    private readonly SemaphoreSlim _transition = new(1, 1);
    private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly OwnedCancellationSignal _late = new();
    private readonly ExtendableDeadline _deadline;
    private bool _ended;
    private ExecTool.BoundedUtf8Capture? _stdout;
    private ExecTool.BoundedUtf8Capture? _stderr;

    internal MovableExecution()
    {
        DeadlineToken = _late.Token;
        _deadline = new(_late.Cancel);
    }

    /// <summary>Stable once <see cref="EndAsync"/> has returned.</summary>
    internal bool Moved { get; private set; }
    internal TimeSpan Limit => _deadline.Limit;
    internal bool TimedOut => _deadline.Passed;
    internal CancellationToken DeadlineToken { get; }

    /// <summary>The command is about to start: from here it can be moved, and its limit runs.</summary>
    internal void Begin(TimeSpan limit, ExecTool.BoundedUtf8Capture stdout, ExecTool.BoundedUtf8Capture stderr)
    {
        (_stdout, _stderr) = (stdout, stderr);
        _deadline.Start(limit);
        _begun.TrySetResult();
    }

    /// <summary>False when the command already ran out of time.</summary>
    internal bool TrySetLimit(TimeSpan limit) => _deadline.TryChange(limit);

    /// <summary>The command ended: no move after this, and one that was under way has finished. Its output can now be read.</summary>
    internal async Task EndAsync()
    {
        await _transition.WaitAsync(CancellationToken.None);
        _ended = true;
        _deadline.Dispose();
        _transition.Release();
        _begun.TrySetResult();
    }

    /// <summary>
    /// Continues the output in <paramref name="directory"/>, from its first byte, and calls <paramref name="commit"/>, which
    /// decides. Without its consent the output stays where it was. The command's writer waits meanwhile.
    /// </summary>
    internal async Task<(string Outcome, string? Error)> MoveAsync(string directory, Func<(string Outcome, string? Error)> commit, CancellationToken token)
    {
        await _begun.Task.WaitAsync(token);
        await _transition.WaitAsync(token);
        try
        {
            if (Moved) return (ExecFileMoveResult.Moved, null);
            if (_ended) return (ExecFileMoveResult.NotRunning, null);
            Func<bool, Task> stdout, stderr;
            try
            {
                stdout = await _stdout!.RelocateAsync(directory);
                try { stderr = await _stderr!.RelocateAsync(directory); }
                catch { await stdout(false); throw; }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return (ExecFileMoveResult.Refused, TextBounds.BoundDiagnostic($"Its log files could not be written: {exception.Message}", 500));
            }
            (string Outcome, string? Error) decided = (ExecFileMoveResult.Refused, null);
            try { decided = commit(); }
            finally
            {
                Moved = decided.Outcome == ExecFileMoveResult.Moved;
                try { await stdout(Moved); }
                finally { await stderr(Moved); }
            }
            return decided;
        }
        finally { _transition.Release(); }
    }

    public void Dispose()
    {
        _deadline.Dispose();
        _late.Dispose();
    }
}
