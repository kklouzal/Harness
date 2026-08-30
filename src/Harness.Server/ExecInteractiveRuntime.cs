using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

internal sealed class InteractiveSessionManager : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, InteractiveSession> _sessions = [];
    private readonly HashSet<(Guid AgentId, Guid RunId)> _startingRuns = [];

    internal async Task<InteractiveResult> ExecuteAsync(
        Guid agentId,
        Guid runId,
        string workspace,
        ExecInteractiveTool.Arguments arguments,
        int? activeSessionLimit,
        CancellationToken cancellationToken)
    {
        if (arguments.Action == "start")
        {
            if (activeSessionLimit is not int limit
                || !RuntimeSettingsDefaults.IsValidInteractiveSessionLimit(limit))
                return Error(null, "Interactive session limit is unavailable.");
            return await StartAsync(
                agentId, runId, workspace, arguments, limit, cancellationToken);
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

    internal async Task<int> CloseRunAsync(Guid agentId, Guid runId)
    {
        InteractiveSession[] sessions;
        lock (_gate)
        {
            sessions = _sessions.Values
                .Where(session => session.AgentId == agentId && session.RunId == runId)
                .ToArray();
            foreach (var session in sessions)
                _sessions.Remove(session.SessionId);
        }
        await Task.WhenAll(sessions.Select(session => session.DisposeAsync().AsTask()));
        return sessions.Length;
    }

    internal async Task<int> CloseAllAsync()
    {
        InteractiveSession[] sessions;
        lock (_gate)
        {
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        await Task.WhenAll(sessions.Select(session => session.DisposeAsync().AsTask()));
        return sessions.Length;
    }

    public async ValueTask DisposeAsync() => await CloseAllAsync();

    private async Task<InteractiveResult> StartAsync(
        Guid agentId,
        Guid runId,
        string workspace,
        ExecInteractiveTool.Arguments arguments,
        int activeSessionLimit,
        CancellationToken cancellationToken)
    {
        InteractiveSession[] retired;
        string? admissionError = null;
        var runKey = (agentId, runId);
        lock (_gate)
        {
            retired = _sessions.Values.Where(session =>
                    session.AgentId == agentId && session.RunId == runId && session.IsTerminal)
                .ToArray();
            foreach (var retiredSession in retired)
                _sessions.Remove(retiredSession.SessionId);
            var active = _sessions.Values.Count(session =>
                session.AgentId == agentId && session.RunId == runId && !session.IsTerminal);
            if (_startingRuns.Contains(runKey))
                admissionError = "Another interactive session is currently starting for this run.";
            else if (active >= activeSessionLimit)
                admissionError = $"This run already has {active} active interactive sessions; " +
                                 $"close one before starting another (limit {activeSessionLimit}).";
            else if (_sessions.Count + _startingRuns.Count >= ExecInteractiveTool.MaxTotalSessions)
                admissionError = "The interactive session capacity is currently in use; close a session and retry.";
            else
                _startingRuns.Add(runKey);
        }
        await Task.WhenAll(retired.Select(session => session.DisposeAsync().AsTask()));
        if (admissionError is not null)
            return Error(null, admissionError);
        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseStart(runKey);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var rows = arguments.Rows ?? ExecInteractiveTool.DefaultRows;
        var columns = arguments.Columns ?? ExecInteractiveTool.DefaultColumns;
        var sessionId = Guid.NewGuid();
        InteractiveSession session;
        Process? process = null;
        try
        {
            var startInfo = ExecSandbox.BuildInteractiveStartInfo(
                workspace, arguments.Command!, rows, columns);
            ExecTool.ApplyEnvironment(startInfo, workspace);
            startInfo.Environment["TERM"] = "xterm-256color";
            process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            if (!process.Start())
            {
                process.Dispose();
                ReleaseStart(runKey);
                return Error(null, "Interactive command could not be started.");
            }
            session = new InteractiveSession(
                sessionId, agentId, runId, arguments.Command!, rows, columns, process);
        }
        catch (Exception exception)
        {
            try
            {
                if (process is not null && !process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process startup and exit may race.
            }
            process?.Dispose();
            ReleaseStart(runKey);
            return Error(null, Bound(exception.Message));
        }

        session.Start();
        lock (_gate)
        {
            _startingRuns.Remove(runKey);
            var active = _sessions.Values.Count(candidate =>
                candidate.AgentId == agentId && candidate.RunId == runId && !candidate.IsTerminal);
            if (active >= activeSessionLimit
                || _sessions.Count >= ExecInteractiveTool.MaxTotalSessions)
            {
                admissionError = active >= activeSessionLimit
                    ? $"This run already has {active} active interactive sessions; " +
                      $"close one before starting another (limit {activeSessionLimit})."
                    : "The interactive session capacity is currently in use; close a session and retry.";
            }
            else
            {
                _sessions.Add(sessionId, session);
            }
        }
        if (admissionError is not null)
        {
            await session.DisposeAsync();
            return Error(null, admissionError);
        }

        return await session.ReadForModelAsync(arguments.WaitSeconds, cancellationToken);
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
            return (null, Error(sessionId,
                "Interactive session was not found for this run."));
        }

        var sessions = _sessions.Values
            .Where(session => session.AgentId == agentId && session.RunId == runId)
            .OrderBy(session => session.StartedAt)
            .ToArray();
        var active = sessions.Where(session => !session.IsTerminal).ToArray();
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

    private void ReleaseStart((Guid AgentId, Guid RunId) runKey)
    {
        lock (_gate)
            _startingRuns.Remove(runKey);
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
        value.Length <= ExecTool.MaxErrorLength ? value : value[..ExecTool.MaxErrorLength];
}

internal sealed class InteractiveSession : IAsyncDisposable
{
    private const byte InputOperation = 1;
    private const byte ResizeOperation = 2;
    private const byte TerminateOperation = 3;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly Process _process;
    private readonly MemoryStream _output = new(ExecInteractiveTool.MaxSessionOutputBytes);
    private TaskCompletionSource _changed = NewSignal();
    private readonly StringBuilder _diagnostics = new();
    private Task? _monitor;
    private Task? _expiry;
    private Task? _terminationFallback;
    private int _terminationFrameSent;
    private int _disposed;
    private string _status = "running";
    private int? _exitCode;
    private string? _error;
    private DateTime? _completedAt;
    private int _rows;
    private int _columns;
    private long _modelOffset;

    internal InteractiveSession(
        Guid sessionId,
        Guid agentId,
        Guid runId,
        string command,
        int rows,
        int columns,
        Process process)
    {
        SessionId = sessionId;
        AgentId = agentId;
        RunId = runId;
        Command = command;
        _rows = rows;
        _columns = columns;
        _process = process;
        StartedAt = DateTime.UtcNow;
    }

    internal Guid SessionId { get; }
    internal Guid AgentId { get; }
    internal Guid RunId { get; }
    internal string Command { get; }
    internal DateTime StartedAt { get; }
    internal bool IsTerminal
    {
        get { lock (_stateGate) return _status != "running"; }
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
            if (IsTerminal && (arguments.Input is not null
                               || arguments.InputHex is not null
                               || arguments.Rows is not null
                               || arguments.Columns is not null))
                return ErrorResult(_modelOffset,
                    "Interactive session is already terminal and cannot accept input or resize operations.");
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
                if (IsTerminal)
                    return ErrorResult(_modelOffset,
                        "Interactive session is already terminal and cannot accept input.");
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
            await RequestTerminationAsync("terminated", null);
            await EnsureTerminationStarted().WaitAsync(cancellationToken);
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
                if (_output.Length > observedLength)
                {
                    observedLength = _output.Length;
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
                _output.Length, _rows, _columns, StartedAt, _completedAt, _error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _lifetimeCancellation.Cancel();
        await RequestTerminationAsync("terminated", null);
        await EnsureTerminationStarted();
        if (_expiry is not null)
            await _expiry;
        _process.Dispose();
        _output.Dispose();
        _operationGate.Dispose();
        _writeGate.Dispose();
        _lifetimeCancellation.Dispose();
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
                    _status = "execution_failed";
                    _error = Bound(exception.Message);
                }
                _completedAt ??= DateTime.UtcNow;
                _lifetimeCancellation.Cancel();
                PulseLocked();
            }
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

    private async Task DrainDiagnosticsAsync()
    {
        var buffer = new char[256];
        while (true)
        {
            var count = await _process.StandardError.ReadAsync(buffer);
            if (count == 0)
                return;
            lock (_stateGate)
            {
                var remaining = ExecTool.MaxErrorLength - _diagnostics.Length;
                if (remaining > 0)
                    _diagnostics.Append(buffer, 0, Math.Min(remaining, count));
            }
        }
    }

    private async Task ExpireAsync()
    {
        try
        {
            await Task.Delay(
                ExecInteractiveTool.MaxSessionLifetime,
                _lifetimeCancellation.Token);
            if (!IsTerminal)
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
            if (_status == "running")
            {
                _status = status;
                _error = error;
                PulseLocked();
            }
        }
        if (_process.HasExited || Interlocked.Exchange(ref _terminationFrameSent, 1) != 0)
        {
            _ = EnsureTerminationStarted();
            return;
        }
        try
        {
            await SendFrameAsync(
                TerminateOperation, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        }
        catch
        {
            KillHelper();
        }
        _ = EnsureTerminationStarted();
    }

    private Task EnsureTerminationStarted()
    {
        lock (_stateGate)
            return _terminationFallback ??= EnsureTerminationAsync();
    }

    private async Task EnsureTerminationAsync()
    {
        if (_monitor is null)
            return;
        try
        {
            await _monitor.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            KillHelper();
            try
            {
                await _monitor.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // The runtime container remains the final process-lifetime boundary.
            }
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
        var frame = new byte[5 + payload.Length];
        frame[0] = operation;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), checked((uint)payload.Length));
        payload.CopyTo(frame.AsMemory(5));
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _process.StandardInput.BaseStream.WriteAsync(frame, cancellationToken);
            await _process.StandardInput.BaseStream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private InteractiveResult Snapshot(long offset)
    {
        lock (_stateGate)
            return SnapshotLocked(offset);
    }

    private InteractiveResult SnapshotLocked(long offset)
    {
        if (offset < 0 || offset > _output.Length)
            return ErrorResultLocked(offset,
                $"Output offset {offset} is beyond the current {_output.Length}-byte terminal stream.");
        var bytes = _output.GetBuffer().AsSpan((int)offset, (int)(_output.Length - offset));
        var decoded = DecodeBounded(bytes, _status != "running");
        var nextOffset = offset + decoded.ConsumedBytes;
        return new InteractiveResult(
            SessionId,
            _status,
            _exitCode,
            decoded.Content,
            offset,
            nextOffset,
            _output.Length,
            nextOffset < _output.Length,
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
        _output.Length,
        offset < _output.Length,
        _rows,
        _columns,
        StartedAt,
        DateTime.UtcNow,
        Bound(error));

    private bool IsValidOffset(long offset)
    {
        lock (_stateGate)
            return offset >= 0 && offset <= _output.Length;
    }

    private long OutputLength()
    {
        lock (_stateGate) return _output.Length;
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
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process exit races with cleanup.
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
        value.Length <= ExecTool.MaxErrorLength ? value : value[..ExecTool.MaxErrorLength];

    private sealed record DecodedOutput(string Content, int ConsumedBytes);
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
    int? ActiveSessionLimit);

internal sealed record InteractiveCloseResponse(int Closed);
