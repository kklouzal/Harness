using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

internal sealed class InteractiveSessionManager(
    TrackedFileExecutionRegistry executionScopes,
    Func<string, string, int, int, ProcessStartInfo>? startInfoFactory = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, InteractiveSession> _sessions = [];
    private readonly Dictionary<(Guid AgentId, Guid RunId), PendingStart> _startingRuns = [];
    private bool _stopping;

    internal int LiveSessionCount
    {
        get { lock (_gate) return _sessions.Count + _startingRuns.Count; }
    }

    internal async Task<InteractiveResult> ExecuteAsync(
        Guid agentId,
        Guid runId,
        string workspace,
        ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken,
        ExecFileFence? fence = null,
        Func<PreparedSandboxRoot>? prepareRoot = null,
        string retention = InteractiveRetention.Bounded,
        ExecRequestNumber? request = null)
    {
        if (arguments.Action == "start")
        {
            if (activeSessionLimit is not int limit
                || !RuntimeSettingsDefaults.IsValidInteractiveSessionLimit(limit))
                return Error(null, "Interactive session limit is unavailable.");
            if (!InteractiveRetention.IsValid(retention))
                return Error(null, "Interactive output retention is invalid.");
            return await StartAsync(
                agentId, runId, workspace, arguments, limit, cancellationToken, fence, prepareRoot, retention, request);
        }

        InteractiveSession? session;
        InteractiveResult? resolutionError;
        lock (_gate)
        {
            (session, resolutionError) = ResolveSessionLocked(
                agentId, runId, arguments.SessionId);
        }
        if (resolutionError is not null)
            return resolutionError;

        return arguments.Action == "close"
            ? await session!.CloseAndReadForModelAsync(cancellationToken)
            : await session!.InteractAsync(arguments, cancellationToken);
    }

    internal IReadOnlyList<InteractiveSessionSummary> List(Guid agentId, Guid runId)
    {
        lock (_gate)
        {
            return _sessions.Values
                .Where(session => session.AgentId == agentId && session.RunId == runId)
                .Select(session => session.Summary())
                .OrderBy(session => session.StartedAt)
                .ToArray();
        }
    }

    internal async Task<InteractiveResult> ReadAsync(
        Guid agentId,
        Guid runId,
        Guid sessionId,
        long offset,
        int waitSeconds,
        CancellationToken cancellationToken)
    {
        InteractiveSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out session);
            if (session is null || session.AgentId != agentId || session.RunId != runId)
                session = null;
        }
        return session is null
            ? Error(sessionId, "Interactive session was not found for this run.")
            : await session.ReadAsync(offset, waitSeconds, cancellationToken);
    }

    internal async Task<int> CloseRunAsync(Guid agentId, Guid runId, ExecRequestNumber? request = null)
    {
        InteractiveSession[] sessions;
        Task startCompletion;
        Exception? fenceFailure;
        lock (_gate)
        {
            fenceFailure = FenceRunsLocked([(agentId, runId)], request);
            startCompletion = _startingRuns.TryGetValue((agentId, runId), out var start)
                ? start.Close() : Task.CompletedTask;
            sessions = _sessions.Values
                .Where(session => session.AgentId == agentId && session.RunId == runId)
                .ToArray();
        }
        return await CloseOwnedAsync(sessions, [startCompletion], fenceFailure);
    }

    internal async Task<int> CloseAllAsync()
    {
        InteractiveSession[] sessions;
        Task[] starts;
        Exception? fenceFailure;
        lock (_gate)
        {
            fenceFailure = FenceRunsLocked(_startingRuns.Keys.Concat(
                _sessions.Values.Select(session => (session.AgentId, session.RunId))).Distinct());
            starts = _startingRuns.Values.Select(start => start.Close()).ToArray();
            sessions = _sessions.Values.ToArray();
        }
        return await CloseOwnedAsync(sessions, starts, fenceFailure);
    }

    private Exception? FenceRunsLocked(IEnumerable<(Guid AgentId, Guid RunId)> runs, ExecRequestNumber? request = null)
    {
        try
        {
            foreach (var run in runs)
                executionScopes.FenceForegroundScope(run.AgentId, run.RunId, request);
            return null;
        }
        catch (InvalidOperationException failure)
        {
            // Exhaustion must not prevent owned process cleanup. Close all PTY
            // admission before joining; do not manufacture an acknowledged
            // per-run fence or reopen this manager after shared state resets.
            _stopping = true;
            return new InvalidOperationException(
                "Interactive scope fencing failed; interactive start admission is closed. " +
                "Owned cleanup is still attempted. Controlled execution-runtime replacement is required; no command was replayed.",
                failure);
        }
    }

    private async Task<int> CloseOwnedAsync(InteractiveSession[] sessions, Task[] starts, Exception? fenceFailure)
    {
        var joined = Task.WhenAll(sessions.Select(session => session.DisposeAsync().AsTask()).Concat(starts));
        try
        {
            await joined;
        }
        catch (Exception cleanupFailure)
        {
            var failures = joined.Exception?.InnerExceptions.ToList() ?? [cleanupFailure];
            if (fenceFailure is not null) failures.Insert(0, fenceFailure);
            if (failures.Count == 1) throw;
            throw new AggregateException(
                "Interactive closure failed; every admitted cleanup was joined and ownership remains retained.",
                failures);
        }
        lock (_gate)
            foreach (var session in sessions)
                _sessions.Remove(session.SessionId);
        if (fenceFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fenceFailure).Throw();
        return sessions.Length;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _stopping = true;
        await CloseAllAsync();
    }

    private async Task<InteractiveResult> StartAsync(
        Guid agentId,
        Guid runId,
        string workspace,
        ExecInteractiveTool.Arguments arguments,
        int activeSessionLimit,
        CancellationToken cancellationToken,
        ExecFileFence? fence,
        Func<PreparedSandboxRoot>? prepareRoot,
        string retention,
        ExecRequestNumber? request)
    {
        InteractiveSession[] retired;
        string? admissionError = null;
        var runKey = (agentId, runId);
        PendingStart? start = null;
        Exception? startFailure = null;
        lock (_gate)
        {
            if (_stopping)
                return Error(null, "The interactive runtime is closing; no command was dispatched.");
            if (fence is null)
                return Error(null, "Interactive execution requires a current runtime/generation fence; no command was dispatched.");
            executionScopes.ValidateForegroundScope(fence, agentId, runId, request);
            retired = _sessions.Values.Where(session =>
                    session.AgentId == agentId && session.RunId == runId && session.IsTerminal)
                .ToArray();
            var active = _sessions.Values.Count(session =>
                session.AgentId == agentId && session.RunId == runId && !session.IsStopping);
            if (_startingRuns.ContainsKey(runKey))
                admissionError = "Another interactive session is currently starting for this run.";
            else if (active >= activeSessionLimit)
                admissionError = $"This run already has {active} active interactive sessions; " +
                                 $"close one before starting another (limit {activeSessionLimit}).";
            else if (_sessions.Count - retired.Length + _startingRuns.Count >= ExecInteractiveTool.MaxTotalSessions)
                admissionError = "The interactive session capacity is currently in use; close a session and retry.";
            else
                _startingRuns.Add(runKey, start = new PendingStart());
        }
        try
        {
            await Task.WhenAll(retired.Select(session => session.DisposeAsync().AsTask()));
            lock (_gate)
                foreach (var retiredSession in retired)
                    _sessions.Remove(retiredSession.SessionId);
            if (admissionError is not null)
                return Error(null, admissionError);
            cancellationToken.ThrowIfCancellationRequested();

            var rows = arguments.Rows ?? ExecInteractiveTool.DefaultRows;
            var columns = arguments.Columns ?? ExecInteractiveTool.DefaultColumns;
            var sessionId = Guid.NewGuid();
            InteractiveSession session;
            Process? process = null;
            try
            {
                lock (_gate)
                    if (start!.Closing)
                        return Error(null, "The run closed before its interactive workspace was prepared; no command was dispatched.");
                // Preparation belongs to the already registered start. A close
                // observes its completion before returning, including filesystem
                // work that has begun but has not created a process yet.
                var prepared = prepareRoot?.Invoke();
                workspace = prepared?.WorkingDirectory ?? workspace;
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                    if (start!.Closing)
                        return Error(null, "The run closed while its interactive workspace was being prepared; no command was dispatched.");
                var startInfo = startInfoFactory?.Invoke(workspace, arguments.Command!, rows, columns)
                    ?? ExecSandbox.BuildInteractiveStartInfo(workspace, arguments.Command!, rows, columns, prepared?.Policy);
                ExecTool.ApplyEnvironment(startInfo, workspace, prepared?.Policy);
                startInfo.Environment["TERM"] = "xterm-256color";
                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                if (!process.Start())
                {
                    process.Dispose();
                    return Error(null, "Interactive command could not be started.");
                }
                session = new InteractiveSession(
                    sessionId, agentId, runId, arguments.Command!, rows, columns, process,
                    retention: retention);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                try
                {
                    // Only the launcher, through a proved process handle; its PTY hangup then
                    // ends the command session.
                    if (process is not null && !process.HasExited)
                        _ = StartedProcessSignals.Signal(process, StartedProcessSignals.SigKill);
                }
                catch
                {
                    // Process startup and exit may race.
                }
                process?.Dispose();
                return Error(null, Bound(exception.Message));
            }

            session.Start();
            lock (_gate)
            {
                var active = _sessions.Values.Count(candidate =>
                    candidate.AgentId == agentId && candidate.RunId == runId && !candidate.IsStopping);
                if (start!.Closing || cancellationToken.IsCancellationRequested)
                    admissionError = "The run closed or cancelled while this interactive session was starting.";
                else if (active >= activeSessionLimit
                    || _sessions.Count >= ExecInteractiveTool.MaxTotalSessions)
                {
                    admissionError = active >= activeSessionLimit
                        ? $"This run already has {active} active interactive sessions; " +
                          $"close one before starting another (limit {activeSessionLimit})."
                        : "The interactive session capacity is currently in use; close a session and retry.";
                }
                // Keep even a rejected start owned until its cleanup succeeds.
                // Recovery must also join cleanup that outlives its original caller.
                _sessions.Add(sessionId, session);
                if (admissionError is null)
                {
                    _startingRuns.Remove(runKey);
                    start.Completion.TrySetResult();
                }
            }
            if (admissionError is not null)
            {
                await session.DisposeAsync();
                lock (_gate)
                    _sessions.Remove(sessionId);
                return Error(null, admissionError);
            }

            return await session.ReadForModelAsync(arguments.WaitSeconds, cancellationToken);
        }
        catch (Exception exception)
        {
            startFailure = exception;
            throw;
        }
        finally
        {
            if (start is not null)
            {
                lock (_gate)
                {
                    if (_startingRuns.TryGetValue(runKey, out var current)
                        && ReferenceEquals(current, start))
                        _startingRuns.Remove(runKey);
                    if (startFailure is not null && start.Closing)
                        start.Completion.TrySetException(startFailure);
                    else
                        start.Completion.TrySetResult();
                }
            }
        }
    }

    private (InteractiveSession? Session, InteractiveResult? Error) ResolveSessionLocked(
        Guid agentId,
        Guid runId,
        Guid? requestedSessionId)
    {
        if (requestedSessionId is Guid sessionId)
        {
            if (_sessions.TryGetValue(sessionId, out var requested)
                && requested.AgentId == agentId && requested.RunId == runId)
                return (requested, null);
            // Sessions are run-scoped: an ID from an earlier run (or another agent) is never adopted.
            var current = _sessions.Values
                .Where(session => session.AgentId == agentId && session.RunId == runId && !session.IsStopping)
                .OrderBy(session => session.StartedAt)
                .Select(session => session.SessionId)
                .ToArray();
            return (null, Error(sessionId, current.Length == 0
                ? "Interactive session was not found for this run. Sessions end with the run that started " +
                  "them; use action 'start' to open a new one."
                : "Interactive session was not found for this run. Active sessions in this run: " +
                  string.Join(", ", current) + "."));
        }

        var sessions = _sessions.Values
            .Where(session => session.AgentId == agentId && session.RunId == runId)
            .OrderBy(session => session.StartedAt)
            .ToArray();
        var active = sessions.Where(session => !session.IsStopping).ToArray();
        if (active.Length == 1) return (active[0], null);
        if (active.Length == 0 && sessions.Length == 1) return (sessions[0], null);

        var availableIds = (active.Length > 0 ? active : sessions)
            .Select(session => session.SessionId)
            .ToArray();
        return (null, availableIds.Length == 0
            ? Error(null,
                "No interactive session is available for this run; use action 'start' first.")
            : Error(null,
                $"Multiple interactive sessions are available; provide session_id. Available: " +
                string.Join(", ", availableIds)));
    }

    private sealed class PendingStart
    {
        // Manager lock owns closing and registration. Completion joins any process
        // cleanup when close wins before the new session becomes visible.
        internal bool Closing { get; private set; }
        internal TaskCompletionSource Completion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Close()
        {
            Closing = true;
            return Completion.Task;
        }
    }

    private static InteractiveResult Error(Guid? sessionId, string error) => new(
        sessionId,
        "execution_failed",
        null,
        "",
        0,
        0,
        0,
        false,
        ExecInteractiveTool.DefaultRows,
        ExecInteractiveTool.DefaultColumns,
        null,
        DateTime.UtcNow,
        Bound(error));

    private static string Bound(string value) =>
        TextBounds.BoundDiagnostic(value, ExecTool.MaxErrorLength);
}

internal sealed class InteractiveSession : IAsyncDisposable
{
    private const byte InputOperation = 1;
    private const byte ResizeOperation = 2;
    private const byte TerminateOperation = 3;
    private static readonly TimeSpan DefaultFrameWriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultTerminationGracePeriod = TimeSpan.FromSeconds(5);
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly Process _process;
    private readonly Stream _controlStream;
    private readonly TimeSpan _frameWriteTimeout;
    private readonly TimeSpan _terminationGracePeriod;
    private readonly MemoryStream _output = new(ExecInteractiveTool.MaxSessionOutputBytes);
    private TaskCompletionSource _changed = NewSignal();
    private readonly StringBuilder _diagnostics = new();
    private Task? _monitor;
    private Task? _expiry;
    private Task? _terminationFallback;
    private int _terminationFrameSent;
    private int _forcedTermination;
    internal const string CleanupConfirmedMarker = "Harness interactive cleanup confirmed all owned descendants stopped.";
    private int _cleanupMarkerOffset;
    private bool _cleanupConfirmed;
    private Task? _disposal;
    private string _status = "running";
    private string? _terminationStatus;
    private string? _terminationError;
    private int? _exitCode;
    private string? _error;
    private DateTime? _completedAt;
    private int _rows;
    private int _columns;
    private long _modelOffset;
    // Window retention (user terminals): offsets stay absolute stream positions; the
    // buffer holds the newest bytes and _discarded counts the bytes dropped before it.
    private readonly bool _window;
    private long _discarded;

    internal InteractiveSession(
        Guid sessionId,
        Guid agentId,
        Guid runId,
        string command,
        int rows,
        int columns,
        Process process,
        Stream? controlStream = null,
        TimeSpan? frameWriteTimeout = null,
        TimeSpan? terminationGracePeriod = null,
        string retention = InteractiveRetention.Bounded)
    {
        if (!InteractiveRetention.IsValid(retention))
            throw new ArgumentOutOfRangeException(nameof(retention));
        if (frameWriteTimeout is { } writeTimeout && writeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(frameWriteTimeout));
        if (terminationGracePeriod is { } gracePeriod && gracePeriod <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(terminationGracePeriod));
        SessionId = sessionId;
        AgentId = agentId;
        RunId = runId;
        Command = command;
        _rows = rows;
        _columns = columns;
        _process = process;
        _controlStream = controlStream ?? process.StandardInput.BaseStream;
        _frameWriteTimeout = frameWriteTimeout ?? DefaultFrameWriteTimeout;
        _terminationGracePeriod = terminationGracePeriod ?? DefaultTerminationGracePeriod;
        _window = retention == InteractiveRetention.Window;
        StartedAt = DateTime.UtcNow;
    }

    internal Guid SessionId { get; }
    internal Guid AgentId { get; }
    internal Guid RunId { get; }
    internal string Command { get; }
    internal DateTime StartedAt { get; }
    internal string Retention => _window ? InteractiveRetention.Window : InteractiveRetention.Bounded;
    internal bool IsTerminal
    {
        get { lock (_stateGate) return _status != "running"; }
    }
    internal bool IsStopping
    {
        get
        {
            lock (_stateGate)
                return _status != "running" || _terminationStatus is not null;
        }
    }

    internal void Start()
    {
        _monitor = MonitorAsync();
        _expiry = ExpireAsync();
    }

    internal async Task<InteractiveResult> InteractAsync(
        ExecInteractiveTool.Arguments arguments,
        CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (IsStopping && (arguments.Input is not null
                               || arguments.InputHex is not null
                               || arguments.Rows is not null
                               || arguments.Columns is not null))
                return ErrorResult(_modelOffset,
                    "Interactive session is stopping or terminal and cannot accept input or resize operations.");
            if (arguments.Rows is not null || arguments.Columns is not null)
            {
                var nextRows = arguments.Rows ?? CurrentRows();
                var nextColumns = arguments.Columns ?? CurrentColumns();
                await SendResizeAsync(nextRows, nextColumns, cancellationToken);
                lock (_stateGate)
                {
                    _rows = nextRows;
                    _columns = nextColumns;
                }
            }
            if (arguments.Input is not null || arguments.InputHex is not null)
            {
                if (IsStopping)
                    return ErrorResult(_modelOffset,
                        "Interactive session is stopping or terminal and cannot accept input.");
                byte[] input;
                if (arguments.InputHex is not null)
                {
                    input = Convert.FromHexString(arguments.InputHex);
                }
                else
                {
                    var text = arguments.Input!;
                    if (!arguments.Raw && text[^1] is not ('\n' or '\r'))
                        text += "\n";
                    input = Encoding.UTF8.GetBytes(text);
                }
                await SendFrameAsync(InputOperation, input, cancellationToken);
            }
            // A window terminal's output is read through explicit offsets (its viewers); its
            // control replies carry state only, not a copy of output nobody asked for. The reply
            // is taken at the stream end under the state lock, so output racing the input (an
            // echo) cannot land in it.
            if (_window)
                lock (_stateGate)
                {
                    _modelOffset = EndLocked;
                    return SnapshotLocked(_modelOffset);
                }
            var result = arguments.Input is null && arguments.InputHex is null
                ? await ReadAsync(_modelOffset, arguments.WaitSeconds, cancellationToken)
                : await ReadAfterInputAsync(_modelOffset, arguments.WaitSeconds, cancellationToken);
            _modelOffset = result.NextOffset;
            return result;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal async Task<InteractiveResult> CloseAndReadForModelAsync(
        CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsTerminal)
            {
                await RequestTerminationAsync("terminated", null);
                await EnsureTerminationStarted().WaitAsync(cancellationToken);
            }
            var result = Snapshot(_modelOffset);
            _modelOffset = result.NextOffset;
            return result;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal async Task<InteractiveResult> ReadForModelAsync(
        int waitSeconds,
        CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            var result = await ReadAsync(_modelOffset, waitSeconds, cancellationToken);
            _modelOffset = result.NextOffset;
            return result;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal async Task<InteractiveResult> ReadAsync(
        long offset,
        int waitSeconds,
        CancellationToken cancellationToken)
    {
        if (!IsValidOffset(offset))
            return ErrorResult(offset,
                $"Output offset {offset} is beyond the current {OutputLength()}-byte terminal stream.");
        var wait = TimeSpan.FromSeconds(waitSeconds);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            Task signal;
            lock (_stateGate)
            {
                var snapshot = SnapshotLocked(offset);
                if (snapshot.NextOffset > offset || snapshot.Status != "running"
                    || waitSeconds == 0 || Stopwatch.GetElapsedTime(started) >= wait)
                    return snapshot;
                signal = _changed.Task;
            }

            var remaining = wait - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return Snapshot(offset);
            try
            {
                await signal.WaitAsync(remaining, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Snapshot(offset);
            }
        }
    }

    private async Task<InteractiveResult> ReadAfterInputAsync(
        long offset,
        int waitSeconds,
        CancellationToken cancellationToken)
    {
        if (!IsValidOffset(offset))
            return ErrorResult(offset,
                $"Output offset {offset} is beyond the current {OutputLength()}-byte terminal stream.");
        if (waitSeconds == 0)
            return Snapshot(offset);

        var wait = TimeSpan.FromSeconds(waitSeconds);
        var started = Stopwatch.GetTimestamp();
        var lastOutputAt = started;
        var observedLength = offset;
        var observedOutput = false;
        while (true)
        {
            Task signal;
            lock (_stateGate)
            {
                var snapshot = SnapshotLocked(offset);
                if (EndLocked > observedLength)
                {
                    observedLength = EndLocked;
                    observedOutput = true;
                    lastOutputAt = Stopwatch.GetTimestamp();
                }
                if (snapshot.Status != "running"
                    || Stopwatch.GetElapsedTime(started) >= wait
                    || (observedOutput
                        && Stopwatch.GetElapsedTime(lastOutputAt)
                            >= ExecInteractiveTool.InputObservationQuietPeriod))
                    return snapshot;
                signal = _changed.Task;
            }

            var remaining = wait - Stopwatch.GetElapsedTime(started);
            if (observedOutput)
            {
                var untilQuiet = ExecInteractiveTool.InputObservationQuietPeriod
                                 - Stopwatch.GetElapsedTime(lastOutputAt);
                if (untilQuiet < remaining) remaining = untilQuiet;
            }
            if (remaining <= TimeSpan.Zero)
                continue;
            try
            {
                await signal.WaitAsync(remaining, cancellationToken);
            }
            catch (TimeoutException)
            {
                // Recheck the overall deadline and quiet boundary under the state lock.
            }
        }
    }

    internal InteractiveSessionSummary Summary()
    {
        lock (_stateGate)
        {
            return new InteractiveSessionSummary(
                SessionId, AgentId, RunId, Command, _status, _exitCode,
                EndLocked, _rows, _columns, StartedAt, _completedAt, _error, Retention);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateGate)
            return new(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        _lifetimeCancellation.Cancel();
        await RequestTerminationAsync("terminated", null);
        await EnsureTerminationStarted();
        if (_expiry is not null)
            await _expiry;
        if (Volatile.Read(ref _forcedTermination) != 0 || !_cleanupConfirmed)
            throw new InvalidOperationException(
                "Interactive helper cleanup could not confirm all owned descendants stopped; execution-runtime recovery is required.");
        await _operationGate.WaitAsync();
        try
        {
            await _writeGate.WaitAsync();
            try
            {
                _process.Dispose();
                _lifetimeCancellation.Dispose();
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            _operationGate.Release();
        }
        // Requests can retain a session reference after the manager removes it.
        // Keep terminal output and managed-only gates usable for those final reads;
        // their memory is reclaimed with the session, without racing active waiters.
    }

    private async Task MonitorAsync()
    {
        await Task.Yield();
        try
        {
            var outputReader = DrainOutputAsync();
            var diagnosticReader = DrainDiagnosticsAsync();
            await _process.WaitForExitAsync();
            await Task.WhenAll(outputReader, diagnosticReader);
            lock (_stateGate)
            {
                if (_status == "running")
                {
                    if (_terminationStatus is not null)
                    {
                        _status = _terminationStatus;
                        _error = _terminationError;
                    }
                    else
                    {
                        _exitCode = _process.ExitCode;
                        if (_process.ExitCode == 0)
                        {
                            _status = "succeeded";
                        }
                        else if (_process.ExitCode == 125 && _diagnostics.Length > 0)
                        {
                            _status = "execution_failed";
                            _exitCode = null;
                            _error = Bound(_diagnostics.ToString().Trim());
                        }
                        else
                        {
                            _status = "failed";
                        }
                    }
                }
                _completedAt ??= DateTime.UtcNow;
                _lifetimeCancellation.Cancel();
                PulseLocked();
            }
        }
        catch (Exception exception)
        {
            KillHelper();
            lock (_stateGate)
            {
                if (_status == "running")
                {
                    if (_terminationStatus is not null)
                    {
                        _status = _terminationStatus;
                        _error = _terminationError;
                    }
                    else
                    {
                        _status = "execution_failed";
                        _error = Bound(exception.Message);
                    }
                }
                _completedAt ??= DateTime.UtcNow;
                _lifetimeCancellation.Cancel();
                PulseLocked();
            }
            // Visible terminal state is diagnostic, not confirmation that the
            // process and both readers settled. Disposal must retain this failure.
            throw;
        }
    }

    private async Task DrainOutputAsync()
    {
        var buffer = new byte[8192];
        var limitExceeded = false;
        while (true)
        {
            var count = await _process.StandardOutput.BaseStream.ReadAsync(buffer);
            if (count == 0)
                return;
            var exceededNow = false;
            lock (_stateGate)
            {
                if (_window)
                {
                    AppendToWindowLocked(buffer.AsSpan(0, count));
                    PulseLocked();
                    continue;
                }
                var available = ExecInteractiveTool.MaxSessionOutputBytes - (int)_output.Length;
                var appended = available > 0;
                if (appended)
                    _output.Write(buffer, 0, Math.Min(available, count));
                exceededNow = !limitExceeded && count > available;
                limitExceeded |= exceededNow;
                if (appended || exceededNow)
                    PulseLocked();
            }
            if (exceededNow)
            {
                await RequestTerminationAsync(
                    "output_limit_exceeded",
                    $"Interactive session exceeded the {ExecInteractiveTool.MaxSessionOutputBytes}-byte output limit.");
            }
        }
    }

    /// <summary>
    /// Appends to the sliding window. When the buffer would overflow, the oldest bytes are
    /// dropped down to half the capacity (amortized O(1) copying per byte), and the cut moves
    /// forward to a UTF-8 lead byte so the retained text starts on a scalar boundary.
    /// </summary>
    private void AppendToWindowLocked(ReadOnlySpan<byte> bytes)
    {
        var length = (int)_output.Length;
        if (length + bytes.Length > ExecInteractiveTool.MaxSessionOutputBytes)
        {
            var buffer = _output.GetBuffer();
            var drop = Math.Min(length, length + bytes.Length - ExecInteractiveTool.MaxSessionOutputBytes / 2);
            while (drop < length && (buffer[drop] & 0xC0) == 0x80) drop++;
            Buffer.BlockCopy(buffer, drop, buffer, 0, length - drop);
            _output.SetLength(length - drop);
            _output.Position = _output.Length;
            _discarded += drop;
        }
        _output.Write(bytes);
    }

    private async Task DrainDiagnosticsAsync()
    {
        var buffer = new char[256];
        while (true)
        {
            var count = await _process.StandardError.ReadAsync(buffer);
            lock (_stateGate)
            {
                if (count == 0)
                {
                    if (_cleanupMarkerOffset > 0)
                        AppendDiagnostic(CleanupConfirmedMarker.AsSpan(0, _cleanupMarkerOffset));
                    return;
                }
                // Delay only a possible trusted marker prefix. Exact control lines
                // acknowledge cleanup without becoming user-visible error text.
                for (var index = 0; index < count; index++)
                {
                    var character = buffer[index];
                    if (character == '\n')
                    {
                        if (_cleanupMarkerOffset == CleanupConfirmedMarker.Length)
                            _cleanupConfirmed = true;
                        else
                        {
                            if (_cleanupMarkerOffset > 0)
                                AppendDiagnostic(CleanupConfirmedMarker.AsSpan(0, _cleanupMarkerOffset));
                            AppendDiagnostic("\n");
                        }
                        _cleanupMarkerOffset = 0;
                    }
                    else if (_cleanupMarkerOffset >= 0 && _cleanupMarkerOffset < CleanupConfirmedMarker.Length
                        && character == CleanupConfirmedMarker[_cleanupMarkerOffset])
                        _cleanupMarkerOffset++;
                    else
                    {
                        if (_cleanupMarkerOffset > 0)
                            AppendDiagnostic(CleanupConfirmedMarker.AsSpan(0, _cleanupMarkerOffset));
                        if (_diagnostics.Length < ExecTool.MaxErrorLength)
                            _diagnostics.Append(character);
                        _cleanupMarkerOffset = -1;
                    }
                }
            }
        }
    }

    private void AppendDiagnostic(ReadOnlySpan<char> text)
    {
        var remaining = ExecTool.MaxErrorLength - _diagnostics.Length;
        if (remaining > 0)
            _diagnostics.Append(text[..Math.Min(text.Length, remaining)]);
    }

    private async Task ExpireAsync()
    {
        try
        {
            await Task.Delay(
                ExecInteractiveTool.MaxSessionLifetime,
                _lifetimeCancellation.Token);
            if (!IsStopping)
            {
                await RequestTerminationAsync(
                    "timed_out",
                    "Interactive session reached its one-hour lifetime limit.");
            }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            // Normal process completion or run cleanup.
        }
    }

    private async Task RequestTerminationAsync(
        string status,
        string? error)
    {
        lock (_stateGate)
        {
            if (_status == "running" && _terminationStatus is null)
            {
                _terminationStatus = status;
                _terminationError = error;
                PulseLocked();
            }
        }
        if (_process.HasExited || Interlocked.Exchange(ref _terminationFrameSent, 1) != 0)
        {
            _ = EnsureTerminationStarted();
            return;
        }
        // The fallback must run independently of the graceful frame. A full pipe can
        // otherwise keep this method from ever reaching the process-kill deadline.
        _ = EnsureTerminationStarted();
        try
        {
            await SendFrameAsync(
                TerminateOperation, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        }
        catch
        {
            RetireHelper();
        }
    }

    private Task EnsureTerminationStarted()
    {
        lock (_stateGate)
            return _terminationFallback ??= EnsureTerminationAsync();
    }

    private async Task EnsureTerminationAsync()
    {
        if (_monitor is null)
            throw new InvalidOperationException("Interactive session monitoring was not started; cleanup cannot be confirmed.");
        try
        {
            await _monitor.WaitAsync(_terminationGracePeriod);
        }
        catch (TimeoutException)
        {
            RetireHelper();
            // Requesting a kill is not proof of settlement. Timeout or reader
            // failure remains a cleanup failure, retaining ownership for recovery.
            await _monitor.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    private async Task SendResizeAsync(int rows, int columns, CancellationToken cancellationToken)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(payload, checked((ushort)rows));
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), checked((ushort)columns));
        await SendFrameAsync(ResizeOperation, payload, cancellationToken);
    }

    private async Task SendFrameAsync(
        byte operation,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await WriteFrameAsync(
                _controlStream,
                operation,
                payload,
                cancellationToken,
                _frameWriteTimeout,
                RetireHelper);
        }
        catch
        {
            // A failed stream write has no reliable byte count. Retiring the helper is the
            // only safe response because its next frame boundary may already be ambiguous.
            RetireHelper();
            throw;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    internal static async Task WriteFrameAsync(
        Stream destination,
        byte operation,
        ReadOnlyMemory<byte> payload)
    {
        await WriteFrameCoreAsync(destination, operation, payload);
    }

    internal static async Task WriteFrameAsync(
        Stream destination,
        byte operation,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken,
        TimeSpan timeout,
        Action abort)
    {
        ArgumentNullException.ThrowIfNull(abort);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var write = WriteFrameCoreAsync(destination, operation, payload);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            cancelled);
        using var timeoutCancellation = new CancellationTokenSource();
        var timedOut = Task.Delay(timeout, timeoutCancellation.Token);
        var completed = await Task.WhenAny(write, cancelled.Task, timedOut);
        if (completed == write)
        {
            await timeoutCancellation.CancelAsync();
            await write;
            return;
        }
        var interruptedByCancellation = completed == cancelled.Task;

        // The frame may already be partial, so the stream is terminal. Abort its owner
        // to unblock the uncancellable operation, then observe that operation before the
        // serialized-writer gate can be released and another frame can be admitted.
        try
        {
            abort();
        }
        catch
        {
            // The caller's retirement callback owns cleanup policy. Its failure must not
            // hide the cancellation/timeout contract, and the write is still observed.
        }
        try
        {
            await write;
        }
        catch
        {
            // Retirement commonly turns the pending write into a broken-pipe failure.
        }
        await timeoutCancellation.CancelAsync();

        if (interruptedByCancellation)
            throw new OperationCanceledException(cancellationToken);
        throw new TimeoutException("Interactive control-frame write timed out.");
    }

    private static async Task WriteFrameCoreAsync(
        Stream destination,
        byte operation,
        ReadOnlyMemory<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var frame = new byte[5 + payload.Length];
        frame[0] = operation;
        BinaryPrimitives.WriteUInt32BigEndian(
            frame.AsSpan(1), checked((uint)payload.Length));
        payload.CopyTo(frame.AsMemory(5));

        // Once a frame owns the serialized writer, it must reach the pipe in full.
        // Cancellation remains effective while waiting for that ownership, but using a
        // caller token here could leave a length prefix or payload fragment behind and
        // make every later frame undecodable. The owning send path retires the helper if
        // either operation fails, so an indeterminate write is never followed by reuse.
        await destination.WriteAsync(frame, CancellationToken.None);
        await destination.FlushAsync(CancellationToken.None);
    }

    private InteractiveResult Snapshot(long offset)
    {
        lock (_stateGate)
            return SnapshotLocked(offset);
    }

    // The absolute end of the terminal stream (equal to the buffer length without a window).
    private long EndLocked => _discarded + _output.Length;

    private InteractiveResult SnapshotLocked(long offset)
    {
        var end = EndLocked;
        if (offset < 0 || offset > end)
            return ErrorResultLocked(offset,
                $"Output offset {offset} is beyond the current {end}-byte terminal stream.");
        // A window reader behind the retained bytes resumes at the oldest one; the result's
        // start offset then exceeds the requested offset, which reports the gap.
        var start = Math.Max(offset, _discarded);
        var bytes = _output.GetBuffer().AsSpan((int)(start - _discarded), (int)(end - start));
        var decoded = DecodeBounded(bytes, _status != "running");
        var nextOffset = start + decoded.ConsumedBytes;
        return new InteractiveResult(
            SessionId,
            _status,
            _exitCode,
            decoded.Content,
            start,
            nextOffset,
            end,
            nextOffset < end,
            _rows,
            _columns,
            StartedAt,
            _completedAt,
            _error);
    }

    private InteractiveResult ErrorResult(long offset, string error)
    {
        lock (_stateGate)
            return ErrorResultLocked(offset, error);
    }

    private InteractiveResult ErrorResultLocked(long offset, string error) => new(
        SessionId,
        "execution_failed",
        null,
        "",
        offset,
        offset,
        EndLocked,
        offset < EndLocked,
        _rows,
        _columns,
        StartedAt,
        DateTime.UtcNow,
        Bound(error));

    private bool IsValidOffset(long offset)
    {
        lock (_stateGate)
            return offset >= 0 && offset <= EndLocked;
    }

    private long OutputLength()
    {
        lock (_stateGate) return EndLocked;
    }

    private int CurrentRows()
    {
        lock (_stateGate) return _rows;
    }

    private int CurrentColumns()
    {
        lock (_stateGate) return _columns;
    }

    private void KillHelper()
    {
        try
        {
            if (!_process.HasExited)
            {
                Interlocked.Exchange(ref _forcedTermination, 1);
                // Only the launcher, through a proved process handle: its PTY then hangs up the
                // command session, and the missing cleanup marker leaves settlement unconfirmed.
                _ = StartedProcessSignals.Signal(_process, StartedProcessSignals.SigKill);
            }
        }
        catch
        {
            // Failure to inspect or kill cannot establish descendant settlement.
            Interlocked.Exchange(ref _forcedTermination, 1);
        }
    }

    private void RetireHelper()
    {
        KillHelper();
        try
        {
            _controlStream.Dispose();
        }
        catch
        {
            // Process exit and concurrent retirement may already own the stream.
        }
    }

    private void PulseLocked()
    {
        var completed = _changed;
        _changed = NewSignal();
        completed.TrySetResult();
    }

    private static DecodedOutput DecodeBounded(ReadOnlySpan<byte> bytes, bool sourceComplete)
    {
        var builder = new StringBuilder(Math.Min(bytes.Length, ExecInteractiveTool.MaxResultOutputBytes));
        var encodedBytes = 0;
        var consumedBytes = 0;
        while (consumedBytes < bytes.Length)
        {
            var status = Rune.DecodeFromUtf8(bytes[consumedBytes..], out var rune, out var consumed);
            if (status == OperationStatus.Done)
            {
                // This decoded view is also saved in PostgreSQL audit TEXT.
                // Keep raw byte offsets/input intact while replacing NUL as in
                // other binary-to-text output previews.
                if (rune.Value == 0) rune = Rune.ReplacementChar;
                if (encodedBytes + rune.Utf8SequenceLength > ExecInteractiveTool.MaxResultOutputBytes)
                    break;
                builder.Append(rune);
                encodedBytes += rune.Utf8SequenceLength;
                consumedBytes += consumed;
                continue;
            }
            if (status == OperationStatus.NeedMoreData && !sourceComplete)
                break;
            if (encodedBytes + Rune.ReplacementChar.Utf8SequenceLength
                > ExecInteractiveTool.MaxResultOutputBytes)
                break;
            builder.Append(Rune.ReplacementChar);
            encodedBytes += Rune.ReplacementChar.Utf8SequenceLength;
            consumedBytes += status == OperationStatus.NeedMoreData
                ? bytes.Length - consumedBytes
                : Math.Max(consumed, 1);
        }
        return new DecodedOutput(builder.ToString(), consumedBytes);
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static string Bound(string value) =>
        TextBounds.BoundDiagnostic(value, ExecTool.MaxErrorLength);

    private sealed record DecodedOutput(string Content, int ConsumedBytes);
}

/// <summary>
/// How a PTY retains output. <c>bounded</c> (agent sessions): the first 1 MiB, then the
/// session ends with <c>output_limit_exceeded</c>, so the model's cursor never loses bytes.
/// <c>window</c> (user terminals): the newest 512 KiB-1 MiB stay readable at absolute offsets
/// and older output is dropped; a reader behind the window resumes at its start.
/// </summary>
internal static class InteractiveRetention
{
    internal const string Bounded = "bounded";
    internal const string Window = "window";
    internal static bool IsValid(string? value) => value is Bounded or Window;
}

internal sealed record InteractiveRuntimeRequest(
    string Action,
    Guid AgentId,
    Guid RunId,
    string? Command,
    Guid? SessionId,
    string? Input,
    string? InputHex,
    bool? Raw,
    long? Offset,
    int? WaitSeconds,
    int? Rows,
    int? Columns,
    int? ActiveSessionLimit,
    ExecFileFence? FileFence = null,
    ExecRootDescriptor? Root = null,
    string? Retention = null);

internal sealed record InteractiveCloseResponse(
    [property: System.Text.Json.Serialization.JsonRequired] int Closed,
    [property: System.Text.Json.Serialization.JsonRequired] int ForegroundClosed = 0,
    [property: System.Text.Json.Serialization.JsonRequired] bool ForegroundSettlementConfirmed = true,
    bool PendingLiveOwner = false,
    [property: System.Text.Json.Serialization.JsonRequired] int ControlProtocolVersion = ExecRuntimeClient.ControlProtocolVersion);
