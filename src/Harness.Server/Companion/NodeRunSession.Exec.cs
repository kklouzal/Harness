using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// exec and exec_interactive on a device (specification 15.2): the same receipts and limits as Harness,
// over process.start and process.inspect.
internal sealed partial class NodeRunSession
{
    internal const long MaxDeviceJobSeconds = CompanionProtocol.JobRuntimeMaxMs / 1000;

    /// <param name="LineShells">The shells its submitted lines are read with: its own, and any its command or a line started.</param>
    private sealed record InteractiveDeviceSession(Guid Id, NodeTarget Target, string JobId, IReadOnlyList<string> LineShells)
    {
        // Input after the last newline sent, which the next newline submits as a line (device protections).
        internal TerminalPending Pending = TerminalPending.Empty;
        internal IReadOnlyList<string> Shells = LineShells;
        // Aliases its start command and submitted lines defined, which later lines' uses run (device protections).
        internal IReadOnlyList<DeviceAlias> Aliases = [];
        internal long Offset;
        // The last answer was full, so there can be output it did not hold.
        internal bool HasMore;
        internal int Rows = ExecInteractiveTool.DefaultRows;
        internal int Columns = ExecInteractiveTool.DefaultColumns;
        internal DateTime StartedAt;
        // Output arrives in arbitrary pieces, and a character can straddle two of them (15.2).
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

        internal string Decode(byte[] bytes, bool final)
        {
            var characters = new char[_decoder.GetCharCount(bytes, final)];
            var count = _decoder.GetChars(bytes, characters, final);
            return new string(characters, 0, count);
        }
    }

    /// <summary>Builds the spawn for a model's shell command, represented correctly for that interpreter.</summary>
    internal static (CompanionShell? Shell, string[] Args) ShellCommand(IReadOnlyList<CompanionShell> shells, string? requested, string command)
    {
        var shell = requested is null ? shells.FirstOrDefault()
            : shells.FirstOrDefault(candidate => string.Equals(candidate.Name, requested, StringComparison.OrdinalIgnoreCase));
        if (shell is null) return (null, []);
        var name = shell.Name.ToLowerInvariant();
        string[] args = name switch
        {
            "powershell" or "pwsh" => ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command],
            "cmd" => ["/d", "/s", "/c", command],
            _ => ["-c", command]
        };
        return (shell, args);
    }

    private async Task<(CompanionStartParams? Start, NodeReceipt? Failure, string? Cwd, string? Shell, CompanionDevicePresence? Presence)> BuildStartAsync(NodeTarget target, NodeArguments arguments,
        string command, long runtimeMs, int? rows, int? columns, NodeBook book, CancellationToken cancellationToken)
    {
        var presence = Router.GetPresence(target.DeviceId!.Value);
        if (presence is null) return (null, NodeReceipts.Offline(target.Label, book.Find(target.DeviceId!.Value)?.LastSeenAt, Service.Time.GetUtcNow(), Available(book)), null, null, null);
        var (shell, args) = ShellCommand(presence.Shells, arguments.Shell, command);
        if (shell is null)
            return (null, NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.ExecutableMissing,
                presence.Shells.Count == 0
                    ? $"Node {target.Label} advertises no shell, so nothing was run. Tell the user."
                    : $"Node {target.Label} has no shell {arguments.Shell}; nothing was run. It has: {string.Join(", ", presence.Shells.Select(item => item.Name))}.",
                Available(book)), null, null, null);
        var (cwd, directory) = await CommandDirectoryAsync(target, arguments, presence, cancellationToken);
        var start = new CompanionStartParams(shell.Path, args, directory.Length == 0 ? null : directory, null,
            runtimeMs, CompanionProtocol.OutputRetainedDefaultBytes, rows, columns);
        return (start, null, cwd, shell.Name, presence);
    }

    // Where a command runs: the call's cwd (relative to the conversation's directory), else that directory, else the home.
    private async Task<(string? Cwd, string Directory)> CommandDirectoryAsync(NodeTarget target, NodeArguments arguments, CompanionDevicePresence presence,
        CancellationToken cancellationToken)
    {
        if (arguments.Directory is { } classified) return (arguments.Cwd, classified);
        var cwd = arguments.Cwd is { } requested ? await DevicePathAsync(target, requested, cancellationToken) : null;
        return (cwd, cwd ?? await WorkingDirectoryAsync(target, cancellationToken) ?? presence.Home);
    }

    /// <summary>A setting above the device's maximum is a default, not the model's request: it applies up to that maximum.</summary>
    private static int ForegroundSeconds(NodeToolRequest request) =>
        request.TimeoutSeconds ?? (int)Math.Min(request.DefaultForegroundSeconds, MaxDeviceJobSeconds);

    internal static TimeSpan ForegroundLimit(NodeToolRequest request) => TimeSpan.FromSeconds(ForegroundSeconds(request));

    /// <summary>What the job of a command that moved to the background records.</summary>
    internal static ExecTool.ExecResult JobResult(NodeToolOutcome outcome) =>
        outcome.Exec ?? new("interrupted", "", "", null, outcome.Error);

    private async Task<NodeToolOutcome> ExecForegroundAsync(NodeTarget target, NodeArguments arguments, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var seconds = ForegroundSeconds(request);
        if (seconds > MaxDeviceJobSeconds)
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.InvalidParams,
                $"A command on a device runs for at most {MaxDeviceJobSeconds} seconds; nothing was run. Use a shorter timeout_seconds.", Available(book)));
        var (start, failure, cwd, _, _) = await BuildStartAsync(target, arguments, request.Command!, seconds * 1000L, null, null, book, cancellationToken);
        if (failure is not null) return NodeToolOutcome.Failed(failure);
        var (started, job) = await StartJobAsync(target, start!, request.ExecutionId, cancellationToken);
        if (job is null) return NodeToolOutcome.Failed(ToReceipt(target, started, book, "exec"));
        try
        {
            if (cwd is not null) await SaveWorkingDirectoryAsync(target, cwd, CancellationToken.None);
            return await FollowForegroundAsync(target, job, seconds, request, book, cancellationToken);
        }
        catch
        {
            // Nothing else follows this job: left alone, it would run to its limit.
            await CancelJobAsync(target, job.JobId);
            throw;
        }
    }

    private async Task<NodeToolOutcome> FollowForegroundAsync(NodeTarget target, CompanionStartResult job, int seconds, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var outputDirectory = $".harness/exec-output/{request.ExecutionId:N}";
        using var stdout = new ExecTool.BoundedUtf8Capture(request.MaxOutputBytes, request.Workspace, outputDirectory, "stdout.log");
        using var stderr = new ExecTool.BoundedUtf8Capture(request.MaxOutputBytes, request.Workspace, outputDirectory, "stderr.log");
        var stdoutPipe = new Pipe();
        var stderrPipe = new Pipe();
        var stdoutCopy = Task.Run(() => stdout.CopyFromAsync(stdoutPipe.Reader.AsStream()), CancellationToken.None);
        var stderrCopy = Task.Run(() => stderr.CopyFromAsync(stderrPipe.Reader.AsStream()), CancellationToken.None);
        var poll = new DeviceJobPoll(Router, target.DeviceId!.Value, job.JobId, Service.Options.PollInterval, Service.Time);
        request.Held?.Begin(TimeSpan.FromSeconds(seconds), stdout, stderr);
        DeviceJobTerminal terminal;
        try
        {
            terminal = await poll.RunAsync(async (chunk, isError, token) =>
            {
                var pipe = isError ? stderrPipe : stdoutPipe;
                await pipe.Writer.WriteAsync(chunk, token);
            }, TimeSpan.FromSeconds(seconds + 10), Service.Options.ReconnectGrace, cancellationToken);
        }
        finally
        {
            await stdoutPipe.Writer.CompleteAsync();
            await stderrPipe.Writer.CompleteAsync();
            // Joined on every path: the captures these write into are disposed when this method leaves.
            await Task.WhenAll(stdoutCopy, stderrCopy).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        await Task.WhenAll(stdoutCopy, stderrCopy);
        if (request.Held is { } held) await held.EndAsync();
        var outResult = stdout.GetResult();
        var errResult = stderr.GetResult();
        if (terminal.Outcome == DeviceJobEnd.Lost)
        {
            // The job's fate is unknown: reported with what arrived, never repeated, and the run continues.
            var entry = book.Find(target.DeviceId!.Value);
            var unknown = NodeReceipts.Unknown(target.Label, "exec", Available(book), entry?.LastSeenAt) with
            {
                Partial = new JsonObject { ["stdout"] = outResult.Preview, ["stderr"] = errResult.Preview, ["job_id"] = job.JobId }
            };
            return NodeToolOutcome.Failed(unknown);
        }
        if (terminal.Outcome == DeviceJobEnd.TimedOut) await CancelJobAsync(target, job.JobId);
        var (status, exitCode, error) = terminal.Describe();
        var result = new ExecTool.ExecResult(status, outResult.Preview, errResult.Preview, exitCode, error,
            outResult.ByteCount, outResult.Truncated, outResult.Spilled, outResult.SpillPath, outResult.SpillError,
            errResult.ByteCount, errResult.Truncated, errResult.Spilled, errResult.SpillPath, errResult.SpillError,
            ProcessSettlementConfirmed: true);
        var content = WithNode(ExecTool.ToProviderPayload(result), target.Label).ToJsonString(ModelInputJson.Options);
        return new(new(content, status == "succeeded"), status == "succeeded" ? null : error ?? $"The command ended as {status}.") { Exec = result };
    }

    private async Task CancelJobAsync(NodeTarget target, string jobId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds));
        try
        {
            await Router.CallAsync(target.DeviceId!.Value, new CompanionCall(CompanionProtocol.Methods.ProcessCancel,
                new CompanionJobParams(jobId), RunId: Claim.Id, Origin: _origin), deadline.Token);
        }
        catch (OperationCanceledException)
        {
            // Lost connection cancels owned jobs on the device (12.3); there is nothing further to send.
        }
    }

    private async Task<NodeToolOutcome> ExecBackgroundAsync(NodeTarget target, NodeArguments arguments, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var seconds = request.TimeoutSeconds ?? (int)Math.Min(request.DefaultBackgroundSeconds, MaxDeviceJobSeconds);
        if (seconds == -1 || seconds > MaxDeviceJobSeconds)
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(target.Label, CompanionProtocol.Errors.InvalidParams,
                $"A background job on a device runs for at most {MaxDeviceJobSeconds} seconds, and unlimited is not available there; nothing was run.", Available(book)));
        var (start, failure, cwd, _, _) = await BuildStartAsync(target, arguments, request.Command!, seconds * 1000L, null, null, book, cancellationToken);
        if (failure is not null) return NodeToolOutcome.Failed(failure);
        var (jobId, _, refused) = await StartRecordedAsync(target, request, start!, request.Command!, request.TimeoutSeconds is null ? "default" : "override", seconds,
            request.SteerOnComplete, request.Yields, null, "exec", book, cancellationToken);
        if (refused is not null) return NodeToolOutcome.Failed(refused);
        if (cwd is not null) await SaveWorkingDirectoryAsync(target, cwd, CancellationToken.None);
        var payload = new Dictionary<string, object?>
        {
            ["status"] = "running",
            ["background"] = true,
            ["job_id"] = jobId,
            ["node"] = target.Label,
            ["steer_on_complete"] = request.SteerOnComplete
        };
        if (request.Yields) payload["message"] = BackgroundStart.TurnEnds;
        return NodeToolOutcome.Succeeded(ModelInputJson.Serialize(payload));
    }

    // The durable row before anything reaches the device, so a job or session can never run unrecorded. It says
    // running until something settles it, and only an attached one is followed, so every way out of here settles it.
    private async Task<(Guid Row, CompanionStartResult? Job, NodeReceipt? Failure)> StartRecordedAsync(NodeTarget target, NodeToolRequest request, CompanionStartParams start,
        string command, string timeoutPolicy, int timeoutSeconds, bool steerOnComplete, bool yields, (int Rows, int Columns)? terminal, string tool, NodeBook book, CancellationToken cancellationToken)
    {
        var supervisor = Service.Jobs ?? throw new InvalidOperationException("Device jobs are unavailable.");
        var row = await supervisor.ReserveAsync(Claim, request.AgentId, request.ExecutionId, command, target.DeviceId!.Value,
            timeoutPolicy, timeoutSeconds, steerOnComplete, yields, terminal, cancellationToken);
        CompanionCallOutcome started;
        CompanionStartResult? job;
        try
        {
            (started, job) = await StartJobAsync(target, start, request.ExecutionId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var notSent = new CompanionCallOutcome(request.ExecutionId, "cancelled", null,
                new CompanionErrorBody(CompanionProtocol.Errors.Cancelled, "The run stopped before this command was sent.", false, false), false);
            await supervisor.AbandonAsync(Claim, row, notSent, notSent.Error!.Message, CancellationToken.None);
            throw;
        }
        if (job is null)
        {
            var receipt = ToReceipt(target, started, book, tool);
            await supervisor.AbandonAsync(Claim, row, started, receipt.Error, CancellationToken.None);
            return (row, null, receipt);
        }
        try
        {
            await supervisor.AttachAsync(Claim.OwnerUserId, row, job.JobId, yields, CancellationToken.None);
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException or InvalidOperationException)
        {
            // Harness could not record the handle, so it could never follow or report this job.
            await CancelJobAsync(target, job.JobId);
            var unrecorded = new CompanionCallOutcome(started.CallId, "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown,
                "Harness could not record this job, so it asked the device to cancel it. It may have run for a moment.", true, false), true);
            var receipt = ToReceipt(target, unrecorded, book, tool);
            await supervisor.AbandonAsync(Claim, row, unrecorded, receipt.Error, CancellationToken.None);
            return (row, null, receipt);
        }
        return (row, job, null);
    }

    // process.start with the job it answered. Without a usable answer there is no job to follow, and anything it may
    // have started all the same is cancelled first.
    private async Task<(CompanionCallOutcome Outcome, CompanionStartResult? Job)> StartJobAsync(NodeTarget target, CompanionStartParams start, Guid executionId, CancellationToken cancellationToken)
    {
        var step = NextStep(executionId);
        CompanionCallOutcome started;
        try
        {
            started = await CallAtStepAsync(target, CompanionProtocol.Methods.ProcessStart, start, executionId, step, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CancelUnattachedStartAsync(target, DeviceCallIdentity.For(executionId, step));
            throw;
        }
        if (started.IsOk)
        {
            try
            {
                if (started.ResultAs<CompanionStartResult>() is { } job) return (started, job);
            }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or FormatException) { }
            started = new CompanionCallOutcome(started.CallId, "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown,
                "The device answered that it started this command, with no usable job handle.", true, false), true);
        }
        if (started.Status == "unknown") await CancelUnattachedStartAsync(target, DeviceCallIdentity.For(executionId, step));
        return (started, null);
    }

    // A start with no answer can still have spawned, and a job nobody holds a handle to would run to its limit on a
    // connection that stays up. The device keeps the call's job association for this. A device that cannot be asked
    // has lost its connection, which cancels what it owns (12.3).
    private async Task CancelUnattachedStartAsync(NodeTarget target, Guid callId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds));
        var device = target.DeviceId!.Value;
        try
        {
            while (Router.IsOnline(device))
            {
                var inspected = await Router.InspectCallAsync(device, callId, deadline.Token);
                if (!inspected.IsOk) return;
                var state = inspected.ResultAs<CompanionCallInspectResult>();
                if (state?.JobId is { } job)
                {
                    await Router.CallAsync(device, new CompanionCall(CompanionProtocol.Methods.ProcessCancel,
                        new CompanionJobParams(job), RunId: Claim.Id, Origin: _origin), deadline.Token);
                    return;
                }
                if (state?.State is not ("accepted" or "started")) return;
                await Task.Delay(Service.Options.PollInterval, Service.Time, deadline.Token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ProviderProtocolException or System.Text.Json.JsonException or FormatException)
        {
            // Nothing more can be asked. The device's own limits and disconnect handling still apply.
        }
    }

    private async Task<NodeToolOutcome> InteractiveAsync(NodeTarget target, NodeArguments arguments, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var interactive = request.Interactive ?? throw new InvalidOperationException("Interactive arguments are missing.");
        if (interactive.Action == "start")
        {
            var rows = interactive.Rows ?? ExecInteractiveTool.DefaultRows;
            var columns = interactive.Columns ?? ExecInteractiveTool.DefaultColumns;
            var (start, failure, cwd, shell, presence) = await BuildStartAsync(target, arguments, interactive.Command!, CompanionProtocol.JobRuntimeMaxMs, rows, columns, book, cancellationToken);
            if (failure is not null) return NodeToolOutcome.Failed(failure);
            var (row, job, refused) = await StartRecordedAsync(target, request, start!, interactive.Command!, "override", (int)MaxDeviceJobSeconds, false, false, (rows, columns),
                "exec_interactive", book, cancellationToken);
            if (refused is not null) return NodeToolOutcome.Failed(refused);
            if (cwd is not null) await SaveWorkingDirectoryAsync(target, cwd, CancellationToken.None);
            var session = new InteractiveDeviceSession(row, target, job!.JobId, TerminalShells([shell!], interactive.Command!))
            {
                Rows = rows,
                Columns = columns,
                StartedAt = Service.Time.GetUtcNow().UtcDateTime,
                Aliases = DeviceActionPolicy.AliasesAfter(new(ExecInteractiveTool.Name, presence!.Os, shell, interactive.Command, null, [], presence.Home, [])),
            };
            _terminals[session.Id] = session;
            return await ReadTerminalAsync(session, interactive.WaitSeconds, book, cancellationToken);
        }
        var open = OpenTerminal(target, interactive);
        if (open is null)
            return NodeToolOutcome.Failed(NodeReceipts.Refusal(target.Label, "session_not_found",
                interactive.SessionId is null
                    ? $"Name the session_id: this run has {_terminals.Count} interactive sessions on {target.Label}."
                    : "No such interactive session in this run on this node.", Available(book)));
        if (interactive.Action == "close")
        {
            await CallAsync(target, CompanionProtocol.Methods.ProcessCancel, new CompanionJobParams(open.JobId), request.ExecutionId, null, cancellationToken);
            // Cancelling signals the process and gives it its grace; the receipt reports how it ended.
            var closed = await ReadTerminalAsync(open, (int)CompanionProtocol.ShutdownDeadlineSeconds, book, cancellationToken, untilEnded: true);
            if (!open.HasMore) _terminals.TryRemove(open.Id, out _);
            return closed;
        }
        if (interactive.Rows is not null || interactive.Columns is not null)
        {
            open.Rows = interactive.Rows ?? open.Rows;
            open.Columns = interactive.Columns ?? open.Columns;
            var resized = await CallAsync(target, CompanionProtocol.Methods.ProcessResize, new CompanionResizeParams(open.JobId, open.Rows, open.Columns),
                request.ExecutionId, null, cancellationToken);
            if (!resized.IsOk) return NodeToolOutcome.Failed(ToReceipt(target, resized, book, "exec_interactive"));
            await Service.Jobs!.ResizeTerminalAsync(Claim.OwnerUserId, open.Id, open.Rows, open.Columns, cancellationToken);
        }
        if (TerminalInput(interactive) is { Length: > 0 } input)
        {
            var written = await CallAsync(target, CompanionProtocol.Methods.ProcessStdin,
                new CompanionStdinParams(open.JobId, Convert.ToBase64String(input), null), request.ExecutionId, null, cancellationToken);
            if (!written.IsOk) return NodeToolOutcome.Failed(ToReceipt(target, written, book, "exec_interactive"));
        }
        return await ReadTerminalAsync(open, interactive.WaitSeconds, book, cancellationToken);
    }

    // The session a call names, or the only one this run has on its device.
    private InteractiveDeviceSession? OpenTerminal(NodeTarget target, ExecInteractiveTool.Arguments interactive) =>
        interactive.SessionId is { } id
            ? _terminals.GetValueOrDefault(id)
            : _terminals.Values.Where(item => item.Target.DeviceId == target.DeviceId).ToArray() is [var only] ? only : null;

    internal static byte[] TerminalInput(ExecInteractiveTool.Arguments interactive)
    {
        if (interactive.InputHex is { } hex) return Convert.FromHexString(hex);
        if (string.IsNullOrEmpty(interactive.Input)) return [];
        var text = interactive.Raw || interactive.Input.EndsWith('\n') || interactive.Input.EndsWith('\r') ? interactive.Input : interactive.Input + "\n";
        return Encoding.UTF8.GetBytes(text);
    }

    private async Task<NodeToolOutcome> ReadTerminalAsync(InteractiveDeviceSession session, int waitSeconds, NodeBook book, CancellationToken cancellationToken, bool untilEnded = false)
    {
        var device = session.Target.DeviceId!.Value;
        var deadline = Service.Time.GetUtcNow() + TimeSpan.FromSeconds(waitSeconds);
        using var output = new MemoryStream();
        var quiet = TimeSpan.Zero;
        while (true)
        {
            var inspected = await Router.CallAsync(device, new CompanionCall(CompanionProtocol.Methods.ProcessInspect,
                new CompanionInspectParams(session.JobId, session.Offset, null, (int)Math.Min(CompanionProtocol.ProcessChunkBytes, ExecInteractiveTool.MaxResultOutputBytes - output.Length)),
                RunId: Claim.Id, Origin: _origin), cancellationToken);
            if (!inspected.IsOk) return NodeToolOutcome.Failed(ToReceipt(session.Target, inspected, book, "exec_interactive"));
            var state = inspected.ResultAs<CompanionInspectResult>() ?? throw new ProviderProtocolException("The device returned no job state.");
            var (chunk, next) = DeviceJobPoll.Read(state.Stdout, session.Offset);
            if (chunk.Length > 0) { output.Write(chunk); quiet = TimeSpan.Zero; }
            session.Offset = next;
            var ended = state.State != "running";
            // The next call reads the rest, also of a program that has ended.
            session.HasMore = output.Length >= ExecInteractiveTool.MaxResultOutputBytes;
            if (ended && chunk.Length > 0 && !session.HasMore) continue;
            if (ended || session.HasMore || Service.Time.GetUtcNow() >= deadline
                || (!untilEnded && output.Length > 0 && quiet >= ExecInteractiveTool.InputObservationQuietPeriod))
            {
                var finished = ended && !session.HasMore;
                if (finished) _terminals.TryRemove(session.Id, out _);
                var exit = state.ExitCode ?? (state.Signal is { } signal ? 128 + signal : null);
                var payload = ExecInteractiveTool.ToProviderPayload(new InteractiveResult(session.Id, ended ? "exited" : "running", exit,
                    session.Decode(output.ToArray(), finished), session.Offset - output.Length, session.Offset, session.Offset, session.HasMore,
                    session.Rows, session.Columns, session.StartedAt, ended ? Service.Time.GetUtcNow().UtcDateTime : null, state.Reason));
                return NodeToolOutcome.Succeeded(WithNode(payload, session.Target.Label).ToJsonString(ModelInputJson.Options));
            }
            await Task.Delay(Service.Options.PollInterval, Service.Time, cancellationToken);
            quiet += Service.Options.PollInterval;
        }
    }
}

internal enum DeviceJobEnd { Finished, Lost, TimedOut }

/// <summary>How a device job ended, from its last <c>process.inspect</c>.</summary>
internal sealed record DeviceJobTerminal(DeviceJobEnd Outcome, CompanionInspectResult? State, bool OutputTruncated)
{
    /// <summary>The existing exec status vocabulary, so receipts and exec_jobs read the same as on Harness.</summary>
    internal (string Status, int? ExitCode, string? Error) Describe()
    {
        var truncation = OutputTruncated ? " Some output was discarded by the device's retention limit." : "";
        if (Outcome == DeviceJobEnd.TimedOut) return ("timed_out", null, "The command did not end by its timeout and was cancelled." + truncation);
        if (Outcome == DeviceJobEnd.Lost || State is null)
            return ("interrupted", null, "The device disconnected while this command was executing; its outcome is unknown. Inspect the device before repeating it. No command was replayed." + truncation);
        var reason = State.Reason is { Length: > 0 } text ? " " + TextBounds.BoundDiagnostic(text, 500) : "";
        return State.State switch
        {
            "exited" when State.ExitCode == 0 => ("succeeded", 0, truncation.Length == 0 ? null : truncation.Trim()),
            "exited" => ("failed", State.ExitCode ?? (State.Signal is { } signal ? 128 + signal : 1),
                State.Signal is { } killed ? $"Terminated by signal {killed}.{reason}{truncation}" : truncation.Length == 0 && reason.Length == 0 ? null : (reason + truncation).Trim()),
            "timed_out" => ("timed_out", null, "The command reached its timeout on the device." + reason + truncation),
            // The device ended it, and any request from Harness came too late to be why: it lost its connection (12.3), which a server
            // or proxy replacement causes, or it is stopping or exiting. A caller whose own request ended it says so itself.
            "cancelled" => ("interrupted", null, "The device ended this command before it finished." + reason + " Its partial output is kept. No command was replayed." + truncation),
            "unknown" => ("interrupted", null, "The companion restarted while this command was executing; its outcome is unknown. Inspect the device before repeating it. No command was replayed." + reason + truncation),
            _ => ("execution_failed", null, "The device could not run or observe this command." + reason + truncation)
        };
    }
}

/// <summary>
/// Follows one job with <c>process.inspect</c>, woken early by <c>job_state</c> events, which are only a
/// hint: they can be dropped. A device that disconnects gets a bounded time to return.
/// </summary>
internal sealed class DeviceJobPoll(ICompanionDeviceRouter router, Guid deviceId, string jobId, TimeSpan interval, TimeProvider time,
    long stdoutOffset = 0, long stderrOffset = 0)
{
    internal long StdoutOffset { get; private set; } = stdoutOffset;
    internal long StderrOffset { get; private set; } = stderrOffset;

    internal async Task<DeviceJobTerminal> RunAsync(Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask> onChunk, TimeSpan timeout, TimeSpan reconnectGrace, CancellationToken cancellationToken)
    {
        using var events = router.SubscribeEvents(64);
        var deadline = time.GetUtcNow() + timeout;
        DateTimeOffset? lostAt = null;
        var truncated = false;
        CompanionInspectResult? last = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inspected = await router.CallAsync(deviceId, new CompanionCall(CompanionProtocol.Methods.ProcessInspect,
                new CompanionInspectParams(jobId, StdoutOffset, StderrOffset, (int)CompanionProtocol.ProcessChunkBytes)), cancellationToken);
            if (!inspected.IsOk)
            {
                if (inspected.Error?.Code == CompanionProtocol.Errors.JobUnknown)
                    return new(DeviceJobEnd.Lost, last, truncated);
                if (inspected.Error?.Code is not (NodeErrors.DeviceOffline or CompanionProtocol.Errors.OutcomeUnknown or CompanionProtocol.Errors.Overload)
                    && inspected.Status != "unknown")
                    return new(DeviceJobEnd.Lost, last, truncated);
                lostAt ??= time.GetUtcNow();
                if (time.GetUtcNow() - lostAt >= reconnectGrace) return new(DeviceJobEnd.Lost, last, truncated);
                await WaitAsync(events, cancellationToken);
                continue;
            }
            lostAt = null;
            var state = inspected.ResultAs<CompanionInspectResult>() ?? throw new ProviderProtocolException("The device returned no job state.");
            last = state;
            var (stdout, stdoutNext) = Read(state.Stdout, StdoutOffset);
            var (stderr, stderrNext) = Read(state.Stderr, StderrOffset);
            // A gap means retained output was discarded before it was read: report it, do not hide it.
            truncated |= state.Stdout.Truncated || state.Stderr.Truncated || state.Stdout.Offset > StdoutOffset || state.Stderr.Offset > StderrOffset;
            if (stdout.Length > 0) await onChunk(stdout, false, cancellationToken);
            if (stderr.Length > 0) await onChunk(stderr, true, cancellationToken);
            StdoutOffset = stdoutNext;
            StderrOffset = stderrNext;
            // The device ends a job at its own limit, which comes before this one: only a job it failed to end is cut off while it
            // still writes. What it kept of an ended one is read to its end, however long that takes.
            if (state.State == "running" && time.GetUtcNow() >= deadline) return new(DeviceJobEnd.TimedOut, state, truncated);
            if (stdout.Length > 0 || stderr.Length > 0) continue;
            if (state.State != "running") return new(DeviceJobEnd.Finished, state, truncated);
            await WaitAsync(events, cancellationToken);
        }
    }

    /// <summary>
    /// A chunk's bytes and where the next one starts. A chunk starts where it was asked for, or later after a gap, and ends where
    /// its bytes end. One that says otherwise is refused: a device that gave the same piece again and again would fill the
    /// workspace without an end.
    /// </summary>
    internal static (byte[] Bytes, long Next) Read(CompanionStreamChunk chunk, long asked)
    {
        var bytes = Convert.FromBase64String(chunk.DataB64);
        if (bytes.Length == 0) return (bytes, Math.Max(asked, chunk.NextOffset));
        if (chunk.Offset < asked || chunk.NextOffset != chunk.Offset + bytes.Length)
            throw new ProviderProtocolException("The device returned command output that does not continue from what was already read.");
        return (bytes, chunk.NextOffset);
    }

    private async Task WaitAsync(CompanionEventSubscription events, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(interval);
        try
        {
            while (await events.Events.WaitToReadAsync(linked.Token))
            {
                while (events.Events.TryRead(out var item))
                    if (item.DeviceId == deviceId && item is CompanionJobStateChanged { Job.JobId: var id } && id == jobId) return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }
}
