using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

internal sealed record OwnedPlaywrightReply(
    int ExitCode, string Stdout, string Stderr, bool StdoutTruncated, bool StderrTruncated,
    bool ActionSettled);

internal sealed record OwnedBrowserCloseResult(bool SettlementConfirmed, bool ResourcesRetired, Exception? Failure);
internal readonly record struct OwnedBrowserObservation(bool HasUnsettledAction, bool SettlementConfirmed,
    bool ResourcesRetired, bool CleanupInProgress, bool HasOperationalFailure);

internal enum OwnedBrowserPurpose { ManagedSession, MaintenanceClient }

internal sealed class BrowserActionLease(Guid originRunId)
{
    internal Guid OriginRunId { get; } = originRunId;
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Settlement => _settled.Task;
    internal void ConfirmSettlement() => _settled.TrySetResult();
}

// One admitted HTTP tool operation can open then restore a session and retire
// old/new owners. Its bounded participants outlive a cancelled HTTP observer.
internal sealed class BrowserOperationContext(Guid runId)
{
    internal Guid RunId { get; } = runId;
    private readonly List<(Task Settlement, Func<bool> PendingLive)> _participants = new(4);
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _sealed;
    private Task? _joining;

    internal Task Settlement => _settled.Task;

    internal bool PendingLive
    {
        get
        {
            (Task Settlement, Func<bool> PendingLive)[] participants;
            Task? joining;
            lock (_participants)
            {
                if (_settled.Task.IsCompleted) return false;
                if (!_sealed) return true; // The registry owns this admitted operation callback.
                participants = _participants.ToArray();
                joining = _joining;
            }
            // Do not invoke owner callbacks while holding the collector lock:
            // action admission acquires owner then collector in that order.
            return participants.Any(item => !item.Settlement.IsCompleted && item.PendingLive())
                || joining is { IsCompleted: false } && participants.All(item => item.Settlement.IsCompletedSuccessfully);
        }
    }

    internal void Register(Task settlement, Func<bool> pendingLive)
    {
        lock (_participants)
        {
            if (_sealed)
                throw new InvalidOperationException("Browser operation exceeded its declared settlement participants.");
            if (_participants.Any(item => ReferenceEquals(item.Settlement, settlement))) return;
            if (_participants.Count == 4)
                throw new InvalidOperationException("Browser operation exceeded its declared settlement participants.");
            _participants.Add((settlement, pendingLive));
        }
    }

    internal Task SealAndWaitAsync()
    {
        lock (_participants)
        {
            _sealed = true;
            if (_joining is null || _joining.IsCompleted && !_settled.Task.IsCompleted)
                _joining = ConfirmAsync(_participants.Select(item => item.Settlement).ToArray());
            return _joining;
        }
    }

    private async Task ConfirmAsync(Task[] participants)
    {
        await Task.WhenAll(participants);
        _settled.TrySetResult();
    }
}

internal enum PlaywrightProcessAuthority
{
    Owned = PlaywrightOwnerProtocol.Owned,
    Foreign = PlaywrightOwnerProtocol.Foreign,
    Gone = PlaywrightOwnerProtocol.Gone,
    Unknown = PlaywrightOwnerProtocol.Unknown
}

// One conversation/session owns this process, its private protocol and its
// descendant proof. Caller cancellation leaves an admitted action owned until
// its actual receipt arrives; it never infers daemon completion from CLI death.
internal sealed class PlaywrightSessionOwner : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly object _sync = new();
    private readonly Process _process;
    private readonly FileProcessOwner _proof = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _reader;
    private readonly Task _diagnostics;
    private readonly Task _exit;
    private readonly Task _settlementMonitor;
    private readonly TaskCompletionSource _ownerSettlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Pending? _pending;
    private Inspection? _inspection;
    private TaskCompletionSource<bool>? _pausing;
    private bool _paused;
    private ulong _sequence;
    private bool _closing;
    private bool _settled;
    private bool _retired;
    private bool _actionUnconfirmed;
    private Exception? _failure;
    private Exception? _cleanupFailure;
    private Task<OwnedBrowserCloseResult>? _close;
    private bool _controlClosed;
    private string? _diagnosticText;
    private Task _lastWrite = Task.CompletedTask;
    private readonly OwnedBrowserPurpose _purpose;
    private BrowserActionLease? _actionLease;
    private bool _retirementRequested;

    internal PlaywrightSessionOwner(string workspace, string session,
        OwnedBrowserPurpose purpose = OwnedBrowserPurpose.ManagedSession)
    {
        if (!Enum.IsDefined(purpose) || !TextBounds.IsPersistable(session)
            || purpose == OwnedBrowserPurpose.MaintenanceClient && !IsSupportedMaintenanceAlias(session)
            || purpose == OwnedBrowserPurpose.ManagedSession
                && (!session.StartsWith("conversation-", StringComparison.Ordinal) || Utf8.GetByteCount(session) > 125))
            throw new ArgumentException("Native browser purpose/session identity is not supported.");
        _purpose = purpose;
        _process = new Process { EnableRaisingEvents = true };
        var started = false;
        try
        {
            var path = _proof.Prepare(_process, trusted: true)!;
            _process.StartInfo = ExecSandbox.BuildPlaywrightOwnerStartInfo(workspace, session, path,
                purpose == OwnedBrowserPurpose.MaintenanceClient);
            ExecTool.ApplyEnvironment(_process.StartInfo, workspace);
            started = _proof.Start();
            if (!started) throw new IOException("Native browser owner could not be started.");
        }
        catch (Exception primaryFailure)
        {
            if (!started)
            {
                try { _proof.Dispose(); }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException("Native browser startup and owned resource retirement both failed.",
                        primaryFailure, cleanupFailure);
                }
            }
            throw;
        }
        _reader = ReadRepliesAsync();
        _diagnostics = DrainDiagnosticsAsync();
        _exit = _process.WaitForExitAsync();
        _settlementMonitor = WatchSettlementAsync();
    }

    internal bool HasUnsettledAction
    {
        get { lock (_sync) return _pending is not null || _actionUnconfirmed; }
    }

    internal bool SettlementConfirmed
    {
        get { lock (_sync) return _settled; }
    }

    /// <summary>Whether the browser is stopped, by the native owner's last answer: also one that came after its caller
    /// gave up.</summary>
    internal bool IsPaused
    {
        get { lock (_sync) return _paused; }
    }

    internal string? Diagnostic
    {
        get
        {
            lock (_sync) return TextBounds.BoundDiagnostic(
                string.Join(" ", new[] { _failure?.Message, _cleanupFailure?.Message, _diagnosticText }
                    .Where(value => !string.IsNullOrWhiteSpace(value))),
                ExecTool.MaxErrorLength);
        }
    }

    internal bool ResourcesRetired
    {
        get { lock (_sync) return _retired; }
    }

    internal OwnedBrowserObservation Observe()
    {
        lock (_sync) return new(!_settled && (_pending is not null || _actionUnconfirmed), _settled, _retired,
            _close is { IsCompleted: false } || _retirementRequested
                && (!_exit.IsCompleted || !_reader.IsCompleted || !_diagnostics.IsCompleted || !_lastWrite.IsCompleted
                    || !_settlementMonitor.IsCompleted),
            _failure is not null || _cleanupFailure is not null || _settlementMonitor.IsFaulted);
    }

    internal Task Settlement => _ownerSettlement.Task;

    internal bool PendingLive
    {
        get
        {
            lock (_sync)
            {
                if (_settled) return false;
                if (_pending is not null && !_pending.Completion.Task.IsCompleted) return true;
                // A missing terminal receipt with an idle broker is unknown,
                // not spontaneous progress. Explicit close can begin a real
                // retirement that later confirms the same positive task.
                return (_closing || _retirementRequested)
                    && (!_exit.IsCompleted || !_reader.IsCompleted || !_diagnostics.IsCompleted
                        || !_lastWrite.IsCompleted || !_settlementMonitor.IsCompleted);
            }
        }
    }

    internal static bool IsSupportedMaintenanceAlias(string session) =>
        session.Length > 0 && TextBounds.IsPersistable(session) && !session.Contains('/')
        && !session.Any(char.IsControl) && Utf8.GetByteCount(session) <= 247;

    internal async Task<OwnedPlaywrightReply> ExecuteAsync(IReadOnlyList<string> arguments, CancellationToken caller,
        BrowserOperationContext? operation = null)
    {
        caller.ThrowIfCancellationRequested();
        if (_purpose == OwnedBrowserPurpose.MaintenanceClient
            && (arguments.Count != 3 || arguments[2] != "close"))
            throw new InvalidOperationException("A maintenance browser client can only request a graceful close; it cannot start or adopt a daemon.");
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5), caller);
        caller.ThrowIfCancellationRequested();
        Pending pending;
        byte[] payload;
        Task write;
        lock (_sync)
        {
            if (_closing || _settled)
                throw new InvalidOperationException("Native browser owner is closing; no action was sent.");
            if (_failure is not null)
                throw new IOException("Native browser owner control is unavailable; close the session before retrying.", _failure);
            if (_pending is not null || _inspection is not null || _pausing is not null || _actionUnconfirmed)
                throw new InvalidOperationException(
                    "The preceding browser action is still running or its completion is unconfirmed. " +
                    "No new action was sent. Wait for its actual result or close this session; do not replay the action.");
            if (_sequence == ulong.MaxValue)
                throw new InvalidOperationException("Native browser command identities are exhausted; close the session.");
            payload = EncodeCommand(++_sequence, arguments);
            var action = new BrowserActionLease(operation?.RunId ?? Guid.Empty);
            operation?.Register(action.Settlement, () => PendingLive);
            _actionLease = action;
            _pending = pending = new(_sequence);
            _paused = false; // The native owner continues the browser before it runs a command.
            write = _lastWrite = WriteCommandAsync((byte)PlaywrightOwnerProtocol.Exec, payload);
        }
        await write;
        // WaitAsync cancels only this observation. The owner reader and pending
        // admission stay alive and bounded until the real CLI/backend receipt.
        return await pending.Completion.Task.WaitAsync(caller);
    }

    internal async Task<PlaywrightProcessAuthority> InspectAsync(int processId, ulong startTicks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_purpose == OwnedBrowserPurpose.MaintenanceClient)
            throw new InvalidOperationException("A maintenance close client cannot claim authority over its external target.");
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        token.ThrowIfCancellationRequested();
        Inspection inspection;
        Task write;
        lock (_sync)
        {
            if (_closing || _failure is not null || _pending is not null || _inspection is not null || _pausing is not null
                || _actionUnconfirmed)
                throw new InvalidOperationException("Browser ownership cannot be inspected while its action/control state is unsettled.");
            if (processId <= 0 || _sequence == ulong.MaxValue)
                throw new ArgumentException("Browser process identity is invalid.");
            _inspection = inspection = new(++_sequence);
            var payload = new byte[20];
            BinaryPrimitives.WriteUInt64BigEndian(payload, inspection.Id);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), (uint)processId);
            BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(12), startTicks);
            write = _lastWrite = WriteCommandAsync((byte)PlaywrightOwnerProtocol.Inspect, payload);
        }
        await write;
        return await inspection.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    /// <summary>Stops or continues the whole browser process tree; answers whether it is stopped now. The next action
    /// and closing continue it by themselves.</summary>
    internal async Task<bool> SetPausedAsync(bool paused, CancellationToken token)
    {
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        TaskCompletionSource<bool> pausing;
        Task write;
        lock (_sync)
        {
            if (_closing || _failure is not null || _pending is not null || _inspection is not null || _pausing is not null
                || _actionUnconfirmed)
                throw new InvalidOperationException("A browser cannot be paused or resumed while its action/control state is unsettled.");
            _pausing = pausing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            write = _lastWrite = WriteCommandAsync(
                (byte)(paused ? PlaywrightOwnerProtocol.Pause : PlaywrightOwnerProtocol.Resume), []);
        }
        await write;
        return await pausing.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    internal static byte[] EncodeCommand(ulong id, IReadOnlyList<string> arguments)
    {
        if (id == 0 || arguments.Count is < 3 or > PlaywrightOwnerProtocol.MaxArgs)
            throw new ArgumentException("Native browser command identity/argument count is invalid.");
        var length = 12;
        foreach (var argument in arguments)
        {
            if (argument.Contains('\0')) throw new ArgumentException("Native browser arguments cannot contain NUL.");
            length = checked(length + 4 + Utf8.GetByteCount(argument));
            if (length > PlaywrightOwnerProtocol.MaxInput)
                throw new ArgumentException("Native browser command exceeds its wire bound.");
        }
        var payload = new byte[length];
        BinaryPrimitives.WriteUInt64BigEndian(payload, id);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), (uint)arguments.Count);
        var offset = 12;
        foreach (var argument in arguments)
        {
            var count = Utf8.GetByteCount(argument);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(offset), (uint)count);
            offset += 4;
            Utf8.GetBytes(argument, payload.AsSpan(offset, count));
            offset += count;
        }
        return payload;
    }

    internal static OwnedPlaywrightReply DecodeReply(ReadOnlySpan<byte> payload)
    {
        var fixedBytes = PlaywrightOwnerProtocol.ReplyFixedBytes;
        if (payload.Length < fixedBytes || payload.Length > fixedBytes + PlaywrightOwnerProtocol.MaxStdout + PlaywrightOwnerProtocol.MaxStderr)
            throw new IOException("Native browser reply length is invalid.");
        var exit = BinaryPrimitives.ReadInt32BigEndian(payload[8..]);
        var outFlag = BinaryPrimitives.ReadUInt32BigEndian(payload[12..]);
        var errFlag = BinaryPrimitives.ReadUInt32BigEndian(payload[16..]);
        var outLength = BinaryPrimitives.ReadUInt32BigEndian(payload[20..]);
        var receipt = BinaryPrimitives.ReadUInt32BigEndian(payload[24..]);
        if (exit is < 0 or > 255 || outFlag > 1 || errFlag > 1 || outLength > PlaywrightOwnerProtocol.MaxStdout
            || receipt > 1 || receipt != 0 && exit is not (0 or 1)
            || outLength > payload.Length - fixedBytes || payload.Length - fixedBytes - outLength > PlaywrightOwnerProtocol.MaxStderr)
            throw new IOException("Native browser reply metadata is invalid.");
        if (outFlag != 0 && outLength != PlaywrightOwnerProtocol.MaxStdout
            || errFlag != 0 && payload.Length - fixedBytes - outLength != PlaywrightOwnerProtocol.MaxStderr)
            throw new IOException("Native browser truncation metadata is invalid.");
        var stdout = outFlag == 0 ? Utf8.GetString(payload.Slice(fixedBytes, (int)outLength)) : "";
        var stderr = errFlag == 0 ? Utf8.GetString(payload[(fixedBytes + (int)outLength)..]) : "";
        // Only the owned bootstrap's fulfilled public-program receipt proves
        // this action ended. Generic exits, JSON-shaped noise and lost sockets
        // do not. Full drain + that receipt remains usable after local omission.
        return new(exit, stdout, stderr, outFlag != 0, errFlag != 0, receipt != 0);
    }

    private async Task WriteCommandAsync(byte kind, byte[] payload)
    {
        await _writes.WaitAsync();
        try
        {
            // Finish an admitted frame even if its caller cancels. A partial
            // write poisons the stream and closes the owner, never resynchronizes.
            await InteractiveSession.WriteFrameAsync(_process.StandardInput.BaseStream,
                kind, payload, CancellationToken.None,
                TimeSpan.FromSeconds(5), () => _process.StandardInput.Close());
        }
        catch (Exception failure)
        {
            Exception reported = failure;
            lock (_sync) _retirementRequested = true;
            try { _process.StandardInput.Close(); }
            catch (Exception cleanupFailure) { reported = new AggregateException(failure, cleanupFailure); }
            RecordControlFailure(reported);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(reported).Throw();
        }
        finally { _writes.Release(); }
    }

    private async Task ReadRepliesAsync()
    {
        try
        {
            var stream = _process.StandardOutput.BaseStream;
            var hello = new byte[4];
            await stream.ReadExactlyAsync(hello);
            if (BinaryPrimitives.ReadUInt32BigEndian(hello) != PlaywrightOwnerProtocol.Magic)
                throw new IOException("Native browser owner protocol version is incompatible.");
            _ready.TrySetResult();
            var header = new byte[5];
            while (true)
            {
                var first = await stream.ReadAsync(header.AsMemory(0, 1));
                if (first == 0) break;
                await stream.ReadExactlyAsync(header.AsMemory(1));
                var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
                if (header[0] == PlaywrightOwnerProtocol.Authority && length == 9)
                {
                    var authority = new byte[9];
                    await stream.ReadExactlyAsync(authority);
                    var inspectionId = BinaryPrimitives.ReadUInt64BigEndian(authority);
                    var state = (PlaywrightProcessAuthority)authority[8];
                    if (!Enum.IsDefined(state)) throw new IOException("Native browser authority state is invalid.");
                    Inspection inspection;
                    lock (_sync)
                    {
                        if (_inspection is not { } expected || expected.Id != inspectionId)
                            throw new IOException("Native browser authority belongs to another inspection.");
                        inspection = expected;
                        _inspection = null;
                    }
                    inspection.Completion.TrySetResult(state);
                    continue;
                }
                if (header[0] == PlaywrightOwnerProtocol.Paused && length == 1)
                {
                    var paused = new byte[1];
                    await stream.ReadExactlyAsync(paused);
                    TaskCompletionSource<bool> pausing;
                    lock (_sync)
                    {
                        if (_pausing is not { } expected || paused[0] > 1)
                            throw new IOException("Native browser owner reported an unrequested or invalid pause state.");
                        pausing = expected;
                        _pausing = null;
                        _paused = paused[0] == 1;
                    }
                    pausing.TrySetResult(paused[0] == 1);
                    continue;
                }
                if (header[0] != PlaywrightOwnerProtocol.Completed
                    || length < PlaywrightOwnerProtocol.ReplyFixedBytes
                    || length > PlaywrightOwnerProtocol.ReplyFixedBytes + PlaywrightOwnerProtocol.MaxStdout + PlaywrightOwnerProtocol.MaxStderr)
                    throw new IOException("Native browser owner returned an invalid frame.");
                var payload = new byte[length];
                await stream.ReadExactlyAsync(payload);
                var id = BinaryPrimitives.ReadUInt64BigEndian(payload);
                var reply = DecodeReply(payload);
                Pending pending;
                lock (_sync)
                {
                    if (_pending is not { } expected || expected.Id != id)
                        throw new IOException("Native browser reply belongs to another command.");
                    pending = expected;
                    _pending = null;
                    _actionUnconfirmed = !reply.ActionSettled;
                    if (reply.ActionSettled) _actionLease?.ConfirmSettlement();
                }
                pending.Completion.TrySetResult(reply);
            }
            lock (_sync)
                if (!_closing) throw new IOException("Native browser owner exited before session closure.");
        }
        catch (Exception failure)
        {
            RecordControlFailure(failure);
            lock (_sync) _retirementRequested = true;
            _ready.TrySetException(failure);
            _ = _ready.Task.Exception;
            // Retire the control writer so a malformed response cannot leave a
            // live broker waiting forever while this reader has stopped.
            try { _process.StandardInput.Close(); }
            catch (Exception closeFailure) { RecordControlFailure(closeFailure); }
        }
        finally
        {
            lock (_sync)
            {
                if (_pending is { } pending)
                {
                    pending.Completion.TrySetException(_failure ?? new IOException("Native browser owner closed while an action was outstanding."));
                    _ = pending.Completion.Task.Exception; // The owner also observes calls whose caller already cancelled.
                    _pending = null;
                }
                if (_inspection is { } inspection)
                {
                    inspection.Completion.TrySetException(_failure ?? new IOException("Native browser owner closed during inspection."));
                    _ = inspection.Completion.Task.Exception;
                    _inspection = null;
                }
                if (_pausing is { } pausing)
                {
                    pausing.TrySetException(_failure ?? new IOException("Native browser owner closed during a pause."));
                    _ = pausing.Task.Exception;
                    _pausing = null;
                }
                _paused = false; // Without its control the native owner continues and ends the browser.
            }
        }
    }

    private async Task DrainDiagnosticsAsync()
    {
        var buffer = new byte[4096];
        using var retained = new MemoryStream(PlaywrightOwnerProtocol.MaxStderr);
        int count;
        while ((count = await _process.StandardError.BaseStream.ReadAsync(buffer)) != 0)
        {
            var keep = Math.Min(count, PlaywrightOwnerProtocol.MaxStderr - (int)retained.Length);
            if (keep > 0) retained.Write(buffer, 0, keep);
        }
        lock (_sync) _diagnosticText = TextBounds.BoundDiagnostic(
            Encoding.UTF8.GetString(retained.GetBuffer(), 0, (int)retained.Length), ExecTool.MaxErrorLength);
    }

    private async Task WatchSettlementAsync()
    {
        await _exit;
        Task write;
        lock (_sync) write = _lastWrite;
        var consumers = Task.WhenAll(_reader, _diagnostics, write);
        try { await consumers; }
        catch (Exception failure) { RecordControlFailure(consumers.Exception ?? failure); }
        if (_proof.ConfirmSettlement())
        {
            lock (_sync)
            {
                _settled = true;
                _actionLease?.ConfirmSettlement();
            }
            _ownerSettlement.TrySetResult();
        }
    }

    internal Task<OwnedBrowserCloseResult> CloseAsync()
    {
        lock (_sync)
        {
            _closing = true;
            if (_close is { IsCompleted: true } && !_retired)
            {
                _close = null;
                _cleanupFailure = null;
            }
            return _close ??= CloseOwnedAsync();
        }
    }

    private async Task<OwnedBrowserCloseResult> CloseOwnedAsync()
    {
        await Task.Yield();
        if (!_controlClosed)
        {
            try { _process.StandardInput.Close(); _controlClosed = true; }
            catch (Exception failure)
            {
                lock (_sync) _cleanupFailure = failure;
                return new(false, false, CombinedFailure());
            }
        }
        Task write;
        lock (_sync) write = _lastWrite;
        var joined = Task.WhenAll(_exit, _reader, _diagnostics, write, _settlementMonitor);
        try { await joined.WaitAsync(TimeSpan.FromSeconds(7)); }
        catch (Exception failure)
        {
            lock (_sync)
            {
                _cleanupFailure = joined.Exception ?? failure;
            }
            if (!joined.IsCompleted) return new(false, false, CombinedFailure());
        }
        if (!_proof.ConfirmSettlement())
        {
            var diagnostic = Diagnostic;
            var message = "Native browser owner did not provide its protected descendant-settlement proof.";
            return new(false, false, new IOException(string.IsNullOrWhiteSpace(diagnostic)
                ? message : $"{message} {diagnostic}", CombinedFailure()));
        }
        lock (_sync) _settled = true;
        lock (_sync) _actionLease?.ConfirmSettlement();
        _ownerSettlement.TrySetResult();
        try { _proof.Dispose(); }
        catch (Exception failure)
        {
            lock (_sync) _cleanupFailure = failure;
            return new(true, false, CombinedFailure());
        }
        lock (_sync) _retired = true;
        return new(true, true, CombinedFailure());
    }

    private void RecordControlFailure(Exception failure)
    {
        // A broken control channel admits no further commands: at most the one
        // reader, the one admitted writer and their retirement can fail. Retry
        // timeouts belong to the separate bounded current cleanup outcome.
        lock (_sync)
            _failure = _failure is null ? failure : ReferenceEquals(_failure, failure)
                ? _failure : new AggregateException(_failure, failure);
    }

    private Exception? CombinedFailure()
    {
        lock (_sync) return _failure is null ? _cleanupFailure : _cleanupFailure is null
            ? _failure : new AggregateException(_failure, _cleanupFailure);
    }

    public async ValueTask DisposeAsync()
    {
        var outcome = await CloseAsync();
        if (!outcome.SettlementConfirmed || !outcome.ResourcesRetired)
            throw new InvalidOperationException(
                "Native browser descendant settlement is unconfirmed; ownership remains retained. " +
                "Controlled execution-runtime recovery is required; no action was replayed.", outcome.Failure);
        if (outcome.Failure is not null)
            throw new IOException("Native browser descendants are settled, but its control/cleanup operation failed.", outcome.Failure);
    }

    private sealed record Pending(ulong Id)
    {
        internal TaskCompletionSource<OwnedPlaywrightReply> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Inspection(ulong Id)
    {
        internal TaskCompletionSource<PlaywrightProcessAuthority> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
