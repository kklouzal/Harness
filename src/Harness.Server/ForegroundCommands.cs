using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>What a call that this server itself follows sees of its way to the background (<see cref="ForegroundCommands.HoldAsync"/>).</summary>
internal interface IHeldCall
{
    /// <summary>The Stop of its run, and after a move the cancellation of its job.</summary>
    CancellationToken Token { get; }
    /// <summary>The execution environment, which stays the call's after a move; null when it uses none or none could start.</summary>
    IExecRuntime? Environment { get; }
    /// <summary>The call's command has started, writes here, and can move from now on.</summary>
    void Begin(TimeSpan limit, ExecTool.BoundedUtf8Capture stdout, ExecTool.BoundedUtf8Capture stderr);
    /// <summary>Its output is complete: no move after this, and one that was under way has finished.</summary>
    Task EndAsync();
    /// <summary>The call has its answer and moves no more. False when it already did.</summary>
    Task<bool> AnsweredAsync();
}

/// <summary>
/// The commands and other long calls that runs of this server wait for, and their way to the background while they run
/// (docs/execution.md#moving-a-running-command-to-the-background). The work itself is never started again. At every moment one
/// party answers for it: the run through its open request, and from the committed receipt on the job. A command on Harness is
/// followed by the owner's Pod (<see cref="ExecuteAsync"/>); one on a device or on SSH hosts and an MCP call are followed here
/// (<see cref="HoldAsync"/>), so for those a move only changes who may end them and who gets the result.
/// </summary>
internal sealed class ForegroundCommands(
    IConfiguration configuration,
    IOwnerRuntimes owners,
    ExecJobWorker jobs,
    ExecJobCancellationCoordinator cancellations,
    AssistantDeltaBroadcaster broadcaster,
    IRuntimeSettingsAccessor settings,
    ILogger<ForegroundCommands> logger,
    ExecJobSchedulingPolicy? schedulingPolicy = null,
    TimeProvider? timeProvider = null,
    RunSteeringCoordinator? steering = null)
{
    internal const string OldEnvironmentError =
        "This command stays in the foreground: its execution environment is from an earlier release, which cannot move a running command. It can once the environment has restarted.";
    /// <summary>The bounds of an agent's setting (agents.background_after_seconds). Null, the default, moves nothing by itself.</summary>
    internal const int MinimumAfterSeconds = 5;
    internal const int MaximumAfterSeconds = RuntimeSettingsDefaults.MaximumForegroundExecTimeoutSeconds;
    /// <summary>How long a command runs before it makes way for a message that the user gave the working agent: a short one ends
    /// by then, and the agent reads its result with the message.</summary>
    internal static readonly TimeSpan MakeWayAfter = TimeSpan.FromSeconds(MinimumAfterSeconds);
    internal static bool IsValidAfterSeconds(int? seconds) => seconds is null or (>= MinimumAfterSeconds and <= MaximumAfterSeconds);

    internal const string SchemaSql = """
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS moved boolean NOT NULL DEFAULT false;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS background_after_seconds integer;
        DO $background_after$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='agents'::regclass AND conname='agents_background_after_seconds_check') THEN
                ALTER TABLE agents ADD CONSTRAINT agents_background_after_seconds_check
                    CHECK (background_after_seconds IS NULL OR background_after_seconds BETWEEN 5 AND 86400);
            END IF;
        END $background_after$;
        """;

    /// <summary>Schema 68: a job that its turn ended to wait for (<see cref="BackgroundStart"/>); such a job is <c>moved</c> too.</summary>
    internal const string YieldSchemaSql = """
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS yielded boolean NOT NULL DEFAULT false;
        """;

    private static readonly TimeSpan SettlementTimeout = TimeSpan.FromSeconds(25);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private readonly ExecJobSchedulingPolicy _scheduling = schedulingPolicy ?? ExecJobSchedulingPolicy.Read(configuration);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, Running> _running = new();

    /// <param name="MoveAfter">The agent's setting: when the command moves by itself, or null.</param>
    /// <param name="DeviceId">The device it runs on, or null.</param>
    /// <param name="Start">With <see cref="BackgroundStart.Requested"/> the call begins as a job (<see cref="HoldAsync"/>).</param>
    /// <param name="MakesFile">Its result is a file for the user, a picture or video (<see cref="BackgroundFiles"/>).</param>
    internal sealed record Command(RunWorker.RunClaim Claim, Guid AgentId, ExecutionRoot Root, Guid ExecutionId, string Text,
        TimeSpan Timeout, int MaximumOutputBytes, TimeSpan? MoveAfter = null, Guid? DeviceId = null, BackgroundStart Start = default, bool MakesFile = false)
    {
        internal string Noun => MakesFile ? "call" : "command";

        // What did not go to the background, for the user or, when the model asked for it, for the model.
        internal string Refused(string why) => (Start.Requested ? "Nothing was started: " : $"The {Noun} stays in the foreground: ") + why;
    }

    /// <summary>What the run's model is told: the command's own result, or the saved receipt of its move.</summary>
    internal readonly record struct Outcome(ExecTool.ExecResult? Result, string? Receipt);

    internal enum MoveState { Moved, NotFound, Finished, Refused, Ended }
    /// <param name="Error">Why it did not move, for the user.</param>
    /// <param name="Settled">With <see cref="MoveState.Ended"/>: its processes are proved gone.</param>
    internal sealed record Move(MoveState State, string? Error = null, string? Receipt = null, bool Settled = true);

    /// <param name="runtime">The run's hold on the owner's Pod, which a move takes over; null for a call that needs none.</param>
    /// <param name="execution">Completes with the call.</param>
    /// <param name="result">What its job records; asked for once, after a move.</param>
    private sealed class Running(Command command, IExecRuntime? runtime, ForegroundRequest request, Task execution,
        Func<Task<ExecTool.ExecResult>> result)
    {
        // Set before it is offered, and read only once it is.
        internal long Started;
        internal Lock Gate { get; } = new();
        internal Command Command { get; } = command;
        internal IExecRuntime? Runtime { get; } = runtime;
        internal ForegroundRequest Request { get; } = request;
        internal Task Execution { get; } = execution;
        internal Func<Task<ExecTool.ExecResult>> Result { get; } = result;
        // Null for a command that the Pod follows.
        internal Held? Held;
        // Under the gate, and only the first of them can be set: a move, or the end the run takes its result from.
        internal Task<Move>? Move;
        internal bool Ended;
        // A move the Pod did not answer: there the command may no longer belong to its run, whose end then does not wait for it.
        internal ExecFileFence? Unanswered;
        internal TaskCompletionSource MoveBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<ITimer> _timers = [];

        internal void MoveAfter(TimeSpan after, Action move, TimeProvider time)
        {
            lock (Gate) if (!Ended) _timers.Add(time.CreateTimer(_ => move(), null, after, Timeout.InfiniteTimeSpan));
        }

        internal void StopWaiting()
        {
            lock (Gate)
            {
                Ended = true;
                foreach (var timer in _timers) timer.Dispose();
            }
        }
    }

    /// <param name="output">With streams of its own, which a move continues in the job's logs. Otherwise its result is the output.</param>
    private sealed class Held(ForegroundRequest request, IExecRuntime? environment, MovableExecution? output) : IHeldCall
    {
        internal Running Running = null!;
        internal Action Started = null!;
        public CancellationToken Token { get; } = request.Token;
        public IExecRuntime? Environment { get; } = environment;

        public void Begin(TimeSpan limit, ExecTool.BoundedUtf8Capture stdout, ExecTool.BoundedUtf8Capture stderr)
        {
            output!.Begin(limit, stdout, stderr);
            Started();
        }

        public Task EndAsync() => output?.EndAsync() ?? Task.CompletedTask;

        public async Task<bool> AnsweredAsync()
        {
            while (true)
            {
                Task<Move>? moving;
                lock (Running.Gate)
                {
                    moving = Running.Move;
                    if (moving is null)
                    {
                        Running.Ended = true;
                        return true;
                    }
                }
                // A move that fails late ends the call first, and waits for it.
                if ((await moving.WaitAsync(Token)).State == MoveState.Moved) return false;
            }
        }

        /// <summary>Hands the call to its job. Nothing has changed with any other outcome.</summary>
        internal Task<(string Outcome, string? Error)> MoveAsync(string directory, CancellationToken job, CancellationToken token)
        {
            // Its own time limit goes on, whoever waits.
            (string, string?) Hand() => (request.TryMoveTo(job, Timeout.InfiniteTimeSpan) ? ExecFileMoveResult.Moved : ExecFileMoveResult.NotRunning, null);
            return output?.MoveAsync(directory, Hand, token) ?? Task.FromResult(Hand());
        }
    }

    /// <summary>Runs a foreground command until it ends or moves to the background, whichever comes first.</summary>
    internal async Task<Outcome> ExecuteAsync(Command command, IExecRuntime runtime, CancellationToken runToken)
    {
        // A cold start spends neither the command's limit nor the time before it moves by itself.
        var environment = await runtime.ReadyAsync(runToken);
        var request = new ForegroundRequest(runToken, _time);
        var execution = RequestAsync();
        var running = new Running(command, runtime, request, execution, () => execution);
        Offer(running);
        if (await WaitAsync(running, runToken) is { } move)
            return move.State == MoveState.Moved ? new(null, move.Receipt)
                : new(new("execution_failed", "", "", null, move.Error, ProcessSettlementConfirmed: true), null);
        try { return new(await execution, null); }
        catch when (running.Unanswered is not null)
        {
            await SettleAsync(environment, running.Unanswered, command.ExecutionId);
            throw;
        }

        async Task<ExecTool.ExecResult> RequestAsync()
        {
            using (request)
                return await runtime.ExecuteAsync(command.Root.Descriptor, command.Claim.Id,
                    ExecTool.WithConversationBrowserSession(command.Text, command.Claim.ConversationId),
                    command.Timeout, command.ExecutionId, request, command.MaximumOutputBytes);
        }
    }

    /// <summary>
    /// Runs a call whose work this server follows itself, until it ends or moves to the background: a command on a device or on
    /// SSH hosts, an MCP call, or a picture or video. The receipt is null when it ended as its run's. A call that the model starts
    /// in the background (without streams) takes the same steps before anything of it runs, so it is a job from its first moment.
    /// </summary>
    /// <param name="runtime">The run's Pod for a call that needs one, which the call then keeps (<see cref="IHeldCall.Environment"/>).</param>
    /// <param name="streams">It can move from <see cref="IHeldCall.Begin"/> on, with the output it writes; otherwise at once.</param>
    /// <param name="call">Ends with <see cref="IHeldCall.Token"/>, and with it all it started.</param>
    /// <param name="describe">The result as its job records it. Without streams, its standard output is the whole result.</param>
    internal async Task<(T? Result, string? Receipt)> HoldAsync<T>(Command command, IExecRuntime? runtime, bool streams,
        Func<IHeldCall, Task<T>> call, Func<T, ExecTool.ExecResult> describe, CancellationToken runToken)
    {
        IExecRuntime? environment = null;
        // As for a command on Harness. Without an environment the call says so itself, and cannot move.
        if (runtime is not null)
            try { environment = await runtime.ReadyAsync(runToken); }
            catch (OwnerRuntimeUnavailableException) { }
        var request = new ForegroundRequest(runToken, _time);
        var output = streams ? new MovableExecution() : null;
        var held = new Held(request, environment, output);
        // Known here before it starts, as it may start to offer its move at once.
        var start = new Task<Task<T>>(CallAsync);
        var execution = start.Unwrap();
        if (command.Start.Requested)
        {
            held.Running = new(command, runtime, request, Task.CompletedTask, () =>
            {
                start.Start(TaskScheduler.Default);
                return RecordAsync();
            }) { Held = held };
            var started = await Begin(held.Running, "Started in the background.");
            if (started.State == MoveState.Moved) return (default, started.Receipt);
            request.Dispose();
            runToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(started.Error);
        }
        var running = held.Running = new(command, runtime, request, execution, streams ? async () => Settled(describe(await execution)) : RecordAsync) { Held = held };
        held.Started = () => Offer(running);
        start.RunSynchronously(TaskScheduler.Default);
        if (!streams) held.Started();
        if (await WaitAsync(running, runToken) is not { } move) return (await execution, null);
        return move.State == MoveState.Moved ? (default, move.Receipt) : throw new InvalidOperationException(move.Error);

        async Task<T> CallAsync()
        {
            using (request)
            using (output)
                try { return await call(held); }
                finally { await held.EndAsync(); }
        }

        ExecTool.ExecResult Settled(ExecTool.ExecResult result)
        {
            // Its job was cancelled or the server stops, whatever the call could still say about it.
            if (result.Status != "succeeded") held.Token.ThrowIfCancellationRequested();
            return result with { ExecutionId = command.ExecutionId, Fence = null, ProcessSettlementConfirmed = true };
        }

        async Task<ExecTool.ExecResult> RecordAsync()
        {
            // The logs exist from the start, so exec_status shows a running job with no output yet.
            var failure = await TryWriteAsync("");
            var result = describe(await execution);
            failure ??= await TryWriteAsync(result.Stdout);
            return Settled(result) with { StdoutByteCount = Encoding.UTF8.GetByteCount(result.Stdout), StdoutSpillError = failure };
        }

        async Task<string?> TryWriteAsync(string output)
        {
            try
            {
                foreach (var (name, text) in new[] { ("stdout.log", output), ("stderr.log", "") })
                {
                    using var parent = WorkspaceFileSystem.OpenParent(command.Root.ServerPath,
                        ExecJobStore.JobOutputPath(command.Claim.ConversationId, command.ExecutionId, name), createParents: true);
                    await using var log = parent.OpenOrAppendFile(parent.FileName);
                    await log.WriteAsync(Encoding.UTF8.GetBytes(text));
                }
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return TextBounds.BoundDiagnostic($"Its result could not be saved: {exception.Message}", 500);
            }
        }
    }

    // From here the user's button, the agent's setting and a message for its run reach it.
    private void Offer(Running running)
    {
        running.Started = _time.GetTimestamp();
        _running[running.Command.ExecutionId] = running;
        if (running.Command.MoveAfter is { } after) running.MoveAfter(after, () => _ = MoveAutomaticallyAsync(running, after), _time);
        // For a message that already waited when the call started, or came in its first seconds.
        running.MoveAfter(MakeWayAfter, () => _ = MoveForMessageAsync(running), _time);
    }

    // Null once the call ended as its run's. Otherwise its move, or how a move that could not be saved ended it.
    private async Task<Move?> WaitAsync(Running running, CancellationToken runToken)
    {
        if (steering is not null) steering.MessageAccepted += OnMessage;
        try
        {
            while (true)
            {
                Task began;
                lock (running.Gate) began = running.MoveBegan.Task;
                await Task.WhenAny(running.Execution, began);
                Task<Move>? moving;
                lock (running.Gate)
                {
                    moving = running.Move;
                    if (moving is null) running.Ended |= running.Execution.IsCompleted;
                }
                if (moving is null)
                {
                    if (running.Execution.IsCompleted) return null;
                    continue; // A move that changed nothing has already ended again.
                }
                var move = await moving;
                if (move.State == MoveState.Moved) return move;
                if (move.State != MoveState.Ended) continue;
                runToken.ThrowIfCancellationRequested();
                if (!move.Settled) throw new ForegroundSettlementException(move.Error!);
                return move;
            }
        }
        finally
        {
            if (steering is not null) steering.MessageAccepted -= OnMessage;
            running.StopWaiting();
            _running.TryRemove(running.Command.ExecutionId, out _);
        }

        // The user gave the agent a message for the turn it works on (Steer), which reaches it only between its steps. A call
        // that already runs for a while would hold it back, so it goes on in the background and its result follows as usual.
        void OnMessage(Guid run)
        {
            if (run == running.Command.Claim.Id && _running.ContainsKey(running.Command.ExecutionId)
                && _time.GetElapsedTime(running.Started) >= MakeWayAfter) _ = MoveForMessageAsync(running);
        }
    }

    internal bool IsRunning(Guid ownerUserId, Guid conversationId, Guid executionId) => Find(ownerUserId, conversationId, executionId) is not null;

    private Running? Find(Guid ownerUserId, Guid conversationId, Guid executionId) =>
        _running.TryGetValue(executionId, out var running) && running.Command.Claim.OwnerUserId == ownerUserId
            && running.Command.Claim.ConversationId == conversationId ? running : null;

    /// <summary>The user's request. A second one for the same command returns what the first one did.</summary>
    internal async Task<Move> MoveAsync(Guid ownerUserId, Guid conversationId, Guid executionId, CancellationToken token)
    {
        var ended = false;
        if (Find(ownerUserId, conversationId, executionId) is { } running)
        {
            // Once begun it goes on without its caller.
            var move = await Begin(running, $"The user moved this {running.Command.Noun} to the background.").WaitAsync(token);
            if (move.State != MoveState.Finished) return move;
            ended = true; // Its result may not be saved yet.
        }
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, token);
        await using var command = new NpgsqlCommand("""
            SELECT tool.status, job.id IS NOT NULL FROM tool_executions tool LEFT JOIN exec_jobs job ON job.tool_execution_id=tool.id
            WHERE tool.id=@id AND tool.owner_user_id=@owner AND tool.conversation_id=@conversation;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return new(MoveState.NotFound);
        if (reader.GetBoolean(1)) return new(MoveState.Moved);
        return !ended && reader.GetString(0) is "pending" or "running"
            ? new(MoveState.Refused, "Only a running command, on Harness, a device or an SSH host, a running MCP call or a picture or video in the making can move to the background.")
            : new(MoveState.Finished, "This command has already finished.");
    }

    // Tried once: what stands in the way of it is seldom gone soon, and the user's button still works.
    private async Task MoveAutomaticallyAsync(Running running, TimeSpan after)
    {
        var move = await Begin(running, $"This {running.Command.Noun} had run for {ExecTool.FormatTimeout(after)}, so Harness moved it to the background as this agent is set up.");
        if (move.State == MoveState.Refused && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Command {ToolExecutionId} was not moved to the background automatically: {Reason}", running.Command.ExecutionId, move.Error);
    }

    // Moves the command when a message waits for its run: one for the run's next step, or one that a provider with steering of
    // its own took while the command ran, which it reads after its tool call too.
    private async Task MoveForMessageAsync(Running running)
    {
        var claim = running.Command.Claim;
        try
        {
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, claim.OwnerUserId, CancellationToken.None))
            {
                await using var waits = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM run_steering_requests s JOIN tool_executions tool ON tool.id=@id
                        WHERE s.run_id=@run AND (s.disposition='boundary' AND s.delivery_status='pending'
                            OR s.disposition='steer' AND s.delivery_status='delivered' AND s.delivered_at>=tool.started_at));
                    """, ownerDb.Connection);
                waits.Parameters.AddWithValue("id", running.Command.ExecutionId);
                waits.Parameters.AddWithValue("run", claim.Id);
                if (await waits.ExecuteScalarAsync(CancellationToken.None) is not true) return;
            }
            var move = await Begin(running, $"The user sent a message for this turn, so Harness moved this {running.Command.Noun} to the background and the message reaches you now.");
            if (move.State == MoveState.Refused && logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Command {ToolExecutionId} did not make way for a message: {Reason}", running.Command.ExecutionId, move.Error);
        }
        catch (Exception exception)
        {
            // The message then waits for the command, as for any other step.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Command {ToolExecutionId} could not make way for a message", running.Command.ExecutionId);
        }
    }

    private Task<Move> Begin(Running running, string reason)
    {
        lock (running.Gate)
        {
            if (running.Ended) return Task.FromResult(new Move(MoveState.Finished));
            if (running.Move is { } begun) return begun;
            var decided = new TaskCompletionSource<Move>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!jobs.TryAdopt(host => MoveAndFollowAsync(running, reason, decided, host)))
                return Task.FromResult(new Move(MoveState.Refused, running.Command.Refused("Harness is starting or stopping.")));
            running.Move = decided.Task;
            running.MoveBegan.TrySetResult();
            return decided.Task;
        }
    }

    // One of the job worker's own tasks from the first step, so a stopping server waits for whatever state the move is in.
    private async Task MoveAndFollowAsync(Running running, string reason, TaskCompletionSource<Move> decided, CancellationToken host)
    {
        var command = running.Command;
        var claim = command.Claim;
        var dispatch = new ExecJobWorker.Dispatch { Workspace = command.Root.ServerPath };
        CancellationTokenSource? job = null;
        ExecJobWorker.JobClaim? jobClaim = null;
        Move move;
        try { move = await TryAsync(); }
        catch (Exception exception)
        {
            // Every step after the change of hands answers for its own failure, so nothing has changed here.
            if (logger.IsEnabled(LogLevel.Warning) && !host.IsCancellationRequested)
                logger.LogWarning(exception, "Command {ToolExecutionId} could not be moved to the background", command.ExecutionId);
            move = new(MoveState.Refused, command.Refused(TextBounds.BoundDiagnostic(exception.Message, 500)));
        }
        if (move.State == MoveState.Moved)
        {
            decided.SetResult(move);
            broadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            using (job) await jobs.FollowMovedAsync(jobClaim!, dispatch, running.Result(), job!.Token, host);
            return;
        }
        if (job is not null)
        {
            cancellations.Complete(command.ExecutionId);
            job.Dispose();
        }
        if (dispatch.Lease is { } unused) await unused.DisposeAsync();
        lock (running.Gate)
        {
            running.Move = null;
            running.Ended |= move.State == MoveState.Ended;
            running.MoveBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        decided.SetResult(move);

        async Task<Move> TryAsync()
        {
            if (await RefusalAsync(claim.OwnerUserId, host) is { } refusal) return new(MoveState.Refused, command.Refused(refusal));
            var limitSeconds = (int)Math.Ceiling(command.Timeout.TotalSeconds);
            // The limit of a background command, and never less than this one already has. A held call keeps its own.
            if (running.Held is null) limitSeconds = Math.Max((await settings.GetAsync(host)).BackgroundExecTimeoutSeconds, limitSeconds);
            ExecFileFence? fence = null;
            if (running.Runtime is { } runtime)
            {
                // The job's own hold on the Pod, before the run can let go of its own.
                dispatch.Lease = await owners.AcquireIfRunningAsync(claim.OwnerUserId, OwnerRuntimePurpose.Job, host);
                fence = runtime.FileExecutionFence;
                if (fence is null || dispatch.Lease.Runtime.FileExecutionFence != fence)
                    return new(MoveState.Refused, command.Refused("its execution environment is being replaced."));
            }
            job = cancellations.Register(command.ExecutionId, host);
            var (outcome, error) = running.Held is { } held
                ? await held.MoveAsync(ExecJobStore.JobOutputDirectory(claim.ConversationId, command.ExecutionId), job.Token, host)
                : await MoveInPodAsync(running.Runtime!, fence!, limitSeconds);
            if (outcome == ExecFileMoveResult.NotRunning) return new(MoveState.Finished);
            if (outcome == ExecFileMoveResult.Refused)
                return new(MoveState.Refused, error == OldEnvironmentError ? error : "The command stays in the foreground. " + error);

            // The end of its run no longer ends the command, so from here it becomes a job or is ended here.
            if (running.Held is null) dispatch.Fence = fence;
            jobClaim = new(command.ExecutionId, claim.OwnerUserId, command.AgentId, claim.ConversationId, command.Text, "default", limitSeconds, Moved: true, MakesFile: command.MakesFile);
            try
            {
                if ((running.Held is not null || running.Request.TryMoveTo(job.Token, ExecRuntimeClient.ReplyBudget(TimeSpan.FromSeconds(limitSeconds))))
                    && await SaveAsync(jobClaim, dispatch, command, reason, host) is { } receipt)
                    return new(MoveState.Moved, Receipt: receipt);
                return await EndAsync("The command was stopped together with its run.");
            }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Error))
                    logger.LogError(exception, "Command {ToolExecutionId} was stopped: its move to the background could not be saved", command.ExecutionId);
                return await EndAsync(command.Start.Requested ? command.Refused("its background job could not be saved.")
                    : "The command was stopped because its move to the background could not be saved. It was not run again.");
            }
        }

        async Task<(string Outcome, string? Error)> MoveInPodAsync(IExecRuntime runtime, ExecFileFence fence, int limitSeconds)
        {
            ExecFileMoveResult? answer;
            try
            {
                answer = await MoveInRuntimeAsync(runtime,
                    new(fence, command.ExecutionId, command.AgentId, claim.Id, claim.ConversationId, limitSeconds), host);
            }
            catch
            {
                running.Unanswered = fence;
                throw;
            }
            return answer is null ? (ExecFileMoveResult.Refused, OldEnvironmentError) : (answer.Outcome, answer.Error);
        }

        async Task<Move> EndAsync(string error)
        {
            cancellations.Cancel(command.ExecutionId);
            if (dispatch.Fence is { } fence && !await SettleAsync(dispatch.Lease!.Runtime, fence, command.ExecutionId))
                return new(MoveState.Ended, error + " Harness could not confirm that its processes are gone.", Settled: false);
            // Its request was cancelled above; nothing is left to learn from how it ended.
            await running.Execution.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return new(MoveState.Ended, error);
        }
    }

    /// <summary>Ends a command that no longer ends with its run. True once its processes are proved gone.</summary>
    private async Task<bool> SettleAsync(IExecRuntime runtime, ExecFileFence fence, Guid executionId)
    {
        using var deadline = new CancellationTokenSource(SettlementTimeout);
        try
        {
            var proof = await runtime.CancelFileExecutionAsync(fence, executionId, deadline.Token);
            if (proof.SettlementConfirmed && proof.Fence == fence && proof.ExecutionId == executionId) return true;
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "The end of command {ToolExecutionId} could not be confirmed", executionId);
        }
        return false;
    }

    private async Task<string?> RefusalAsync(Guid ownerUserId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, token);
        // It already runs, so a full lane does not hold it back; a command on Harness is counted there from now on. The others
        // take no lane, as they have no process in a Pod, and are counted here.
        var outstanding = (await _scheduling.ReadCapacityAsync(ownerDb.Connection, null, ownerUserId, token)).OwnerOutstanding;
        await using (var held = new NpgsqlCommand(
            "SELECT count(*) FROM exec_jobs WHERE owner_user_id=@owner AND moved AND status='running' AND process_settled_at IS NOT NULL", ownerDb.Connection))
        {
            held.Parameters.AddWithValue("owner", ownerUserId);
            outstanding += (long)(await held.ExecuteScalarAsync(token))!;
        }
        return outstanding < _scheduling.MaxOutstandingPerOwner ? null
            : $"you already have {outstanding} background commands, and {_scheduling.MaxOutstandingPerOwner} is the most.";
    }

    // The answer can get lost after the move took place. Asking again changes nothing then and returns the same answer. Without
    // one the command stays the run's, whose open request still ends it (Running.Unanswered).
    private static async Task<ExecFileMoveResult?> MoveInRuntimeAsync(IExecRuntime runtime, ExecFileMoveRequest move, CancellationToken token)
    {
        try { return await runtime.MoveToBackgroundAsync(move, token); }
        catch (Exception exception) when (!token.IsCancellationRequested
            && exception is HttpRequestException or IOException or TimeoutException or JsonException)
        { return await runtime.MoveToBackgroundAsync(move, token); }
    }

    // The job and the tool's receipt together, and only while the run and the call are still running: a Stop that came first wins.
    // Without a fence nothing of it runs in a Pod, so no lane is held for it and its row needs no proof of that.
    private async Task<string?> SaveAsync(ExecJobWorker.JobClaim job, ExecJobWorker.Dispatch dispatch, Command call, string reason,
        CancellationToken token)
    {
        var receipt = Receipt(job, call.Start, reason);
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, job.OwnerId, token);
        await ExecJobSchedulingPolicy.LockAsync(ownerDb.Connection, ownerDb.Transaction, token);
        await using (var command = new NpgsqlCommand("""
            WITH authority AS MATERIALIZED (
                SELECT 1 FROM users WHERE id=@owner AND state='active' FOR KEY SHARE
            ), active AS MATERIALIZED (
                SELECT 1 FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND status='running'
                    AND EXISTS (SELECT 1 FROM authority)
                FOR NO KEY UPDATE
            ), receipt AS (
                UPDATE tool_executions SET status='succeeded', stdout=@receipt, exit_code=0, provider_result_content=@receipt,
                    completed_at=GREATEST(clock_timestamp(), started_at)
                WHERE id=@id AND run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND status='running'
                    AND EXISTS (SELECT 1 FROM active)
                RETURNING started_at
            )
            INSERT INTO exec_jobs (id, owner_user_id, agent_id, conversation_id, originating_run_id, tool_execution_id, command,
                timeout_policy, timeout_seconds, steer_on_complete, moved, yielded, status, created_at, started_at, stdout_path, stderr_path,
                execution_runtime_instance_id, execution_runtime_generation, execution_lifecycle_generation, device_id, process_settled_at)
            SELECT @id, @owner, @agent, @conversation, @run, @id, @command, @policy, @timeout, true, true, @yields, 'running',
                started_at, started_at, @stdout, @stderr, @instance, @generation, @lifecycle, @device,
                CASE WHEN @instance IS NULL THEN started_at END
            FROM receipt;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("id", job.Id);
            command.Parameters.AddWithValue("owner", job.OwnerId);
            command.Parameters.AddWithValue("agent", job.AgentId);
            command.Parameters.AddWithValue("conversation", job.ConversationId);
            command.Parameters.AddWithValue("run", call.Claim.Id);
            command.Parameters.AddWithValue("yields", call.Start.Yields);
            command.Parameters.AddWithValue("command", job.Command);
            command.Parameters.AddWithValue("policy", job.TimeoutPolicy);
            command.Parameters.AddWithValue("timeout", job.TimeoutSeconds);
            command.Parameters.AddWithValue("stdout", job.StdoutPath);
            command.Parameters.AddWithValue("stderr", job.StderrPath);
            command.Parameters.Add("instance", NpgsqlDbType.Uuid).Value = (object?)dispatch.Fence?.RuntimeInstanceId ?? DBNull.Value;
            command.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)dispatch.Fence?.Generation ?? DBNull.Value;
            command.Parameters.Add("lifecycle", NpgsqlDbType.Uuid).Value = dispatch.Fence is null ? DBNull.Value : (object)dispatch.Lease!.Generation;
            command.Parameters.Add("device", NpgsqlDbType.Uuid).Value = (object?)call.DeviceId ?? DBNull.Value;
            command.Parameters.AddWithValue("receipt", receipt);
            if (await command.ExecuteNonQueryAsync(token) != 1) return null;
        }
        await ClaimCommit.CommitAsync(_connectionString, ownerDb,
            "SELECT started_at IS NOT NULL FROM exec_jobs WHERE id=@id FOR NO KEY UPDATE NOWAIT", job.Id, token);
        return receipt;
    }

    private static string Receipt(ExecJobWorker.JobClaim job, BackgroundStart start, string reason) => ModelInputJson.Serialize(new
    {
        status = "running",
        background = true,
        job_id = job.Id,
        message = start.Yields ? $"{reason} {BackgroundStart.TurnEnds}"
            : reason + (start.Requested ? "" : " It was not restarted and is still running.") + " Its result will arrive here by itself when it ends. "
            + "Continue with work that does not depend on it; otherwise end your turn with a short note. Do not poll, sleep or set a timer for it.",
        stdout_path = job.StdoutPath,
        stderr_path = job.StderrPath
    });
}
