using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;

/// <summary>
/// The commands that runs of this server wait for, and their way to the background while they run
/// (docs/execution.md#moving-a-running-command-to-the-background). The command itself is never started again. At every moment one
/// party answers for it: the run through its open request, and from the committed receipt on the job.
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

    private static readonly TimeSpan SettlementTimeout = TimeSpan.FromSeconds(25);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    private readonly ExecJobSchedulingPolicy _scheduling = schedulingPolicy ?? ExecJobSchedulingPolicy.Read(configuration);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, Running> _running = new();

    /// <param name="MoveAfter">The agent's setting: when the command moves by itself, or null.</param>
    internal sealed record Command(RunWorker.RunClaim Claim, Guid AgentId, ExecutionRoot Root, Guid ExecutionId, string Text,
        TimeSpan Timeout, int MaximumOutputBytes, TimeSpan? MoveAfter = null);

    /// <summary>What the run's model is told: the command's own result, or the saved receipt of its move.</summary>
    internal readonly record struct Outcome(ExecTool.ExecResult? Result, string? Receipt);

    internal enum MoveState { Moved, NotFound, Finished, Refused, Ended }
    /// <param name="Error">Why it did not move, for the user.</param>
    /// <param name="Settled">With <see cref="MoveState.Ended"/>: its processes are proved gone.</param>
    internal sealed record Move(MoveState State, string? Error = null, string? Receipt = null, bool Settled = true);

    private sealed class Running(Command command, IExecRuntime runtime, ForegroundRequest request, Task<ExecTool.ExecResult> execution, long started)
    {
        internal long Started { get; } = started;
        internal Lock Gate { get; } = new();
        internal Command Command { get; } = command;
        internal IExecRuntime Runtime { get; } = runtime;
        internal ForegroundRequest Request { get; } = request;
        internal Task<ExecTool.ExecResult> Execution { get; } = execution;
        // Under the gate, and only the first of them can be set: a move, or the end the run takes its result from.
        internal Task<Move>? Move;
        internal bool Ended;
        // A move the Pod did not answer: there the command may no longer belong to its run, whose end then does not wait for it.
        internal ExecFileFence? Unanswered;
        internal TaskCompletionSource MoveBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Runs a foreground command until it ends or moves to the background, whichever comes first.</summary>
    internal async Task<Outcome> ExecuteAsync(Command command, IExecRuntime runtime, CancellationToken runToken)
    {
        // A cold start spends neither the command's limit nor the time before it moves by itself.
        var environment = await runtime.ReadyAsync(runToken);
        var request = new ForegroundRequest(runToken, _time);
        var running = new Running(command, runtime, request, RequestAsync(), _time.GetTimestamp());
        _running[command.ExecutionId] = running;
        await using var automatic = command.MoveAfter is { } after
            ? _time.CreateTimer(_ => _ = MoveAutomaticallyAsync(running, after), null, after, Timeout.InfiniteTimeSpan) : null;
        // The timer is for a message that already waited when the command started, or came in its first seconds.
        await using var makeWay = _time.CreateTimer(_ => _ = MoveForMessageAsync(running), null, MakeWayAfter, Timeout.InfiniteTimeSpan);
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
                    if (moving is null) running.Ended = running.Execution.IsCompleted;
                }
                if (moving is null)
                {
                    if (!running.Execution.IsCompleted) continue; // A move that changed nothing has already ended again.
                    try { return new(await running.Execution, null); }
                    catch when (running.Unanswered is not null)
                    {
                        await SettleAsync(environment, running.Unanswered, command.ExecutionId);
                        throw;
                    }
                }
                var move = await moving;
                if (move.State == MoveState.Moved) return new(null, move.Receipt);
                if (move.State != MoveState.Ended) continue;
                runToken.ThrowIfCancellationRequested();
                if (!move.Settled) throw new ForegroundSettlementException(move.Error!);
                return new(new("execution_failed", "", "", null, move.Error, ProcessSettlementConfirmed: true), null);
            }
        }
        finally
        {
            if (steering is not null) steering.MessageAccepted -= OnMessage;
            _running.TryRemove(command.ExecutionId, out _);
        }

        // The user gave the agent a message for the turn it works on (Steer), which reaches it only between its steps. A command
        // that already runs for a while would hold it back, so it goes on in the background and its result follows as usual.
        void OnMessage(Guid run)
        {
            if (run == command.Claim.Id && _time.GetElapsedTime(running.Started) >= MakeWayAfter) _ = MoveForMessageAsync(running);
        }

        async Task<ExecTool.ExecResult> RequestAsync()
        {
            using (request)
                return await runtime.ExecuteAsync(command.Root.Descriptor, command.Claim.Id,
                    ExecTool.WithConversationBrowserSession(command.Text, command.Claim.ConversationId),
                    command.Timeout, command.ExecutionId, request, command.MaximumOutputBytes);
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
            var move = await Begin(running, "The user moved this command to the background.").WaitAsync(token);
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
            ? new(MoveState.Refused, "Only a command that the main agent is running on Harness can move to the background.")
            : new(MoveState.Finished, "This command has already finished.");
    }

    // Tried once: what stands in the way of it is seldom gone soon, and the user's button still works.
    private async Task MoveAutomaticallyAsync(Running running, TimeSpan after)
    {
        var move = await Begin(running, $"This command had run for {ExecTool.FormatTimeout(after)}, so Harness moved it to the background as this agent is set up.");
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
            var move = await Begin(running, "The user sent a message for this turn, so Harness moved this command to the background and the message reaches you now.");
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
                return Task.FromResult(new Move(MoveState.Refused, "Harness is starting or stopping. The command stays in the foreground."));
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
            // Every step after the Pod's answers for its own failure, so nothing has changed hands here.
            if (logger.IsEnabled(LogLevel.Warning) && !host.IsCancellationRequested)
                logger.LogWarning(exception, "Command {ToolExecutionId} could not be moved to the background", command.ExecutionId);
            move = new(MoveState.Refused, "The command stays in the foreground: " + TextBounds.BoundDiagnostic(exception.Message, 500));
        }
        if (move.State == MoveState.Moved)
        {
            decided.SetResult(move);
            broadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
            using (job) await jobs.FollowMovedAsync(jobClaim!, dispatch, running.Execution, job!.Token, host);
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
            if (await RefusalAsync(claim.OwnerUserId, host) is { } refusal) return new(MoveState.Refused, refusal);
            // The limit of a background command, and never less than this one already has.
            var limitSeconds = Math.Max((await settings.GetAsync(host)).BackgroundExecTimeoutSeconds, (int)Math.Ceiling(command.Timeout.TotalSeconds));
            // The job's own hold on the Pod, before the run can let go of its own.
            dispatch.Lease = await owners.AcquireIfRunningAsync(claim.OwnerUserId, OwnerRuntimePurpose.Job, host);
            if (running.Runtime.FileExecutionFence is not { } fence || dispatch.Lease.Runtime.FileExecutionFence != fence)
                return new(MoveState.Refused, "The command stays in the foreground: its execution environment is being replaced.");
            job = cancellations.Register(command.ExecutionId, host);
            ExecFileMoveResult? answer;
            try
            {
                answer = await MoveInRuntimeAsync(running.Runtime,
                    new(fence, command.ExecutionId, command.AgentId, claim.Id, claim.ConversationId, limitSeconds), host);
            }
            catch
            {
                running.Unanswered = fence;
                throw;
            }
            if (answer is null) return new(MoveState.Refused, OldEnvironmentError);
            if (answer.Outcome == ExecFileMoveResult.NotRunning) return new(MoveState.Finished);
            if (answer.Outcome == ExecFileMoveResult.Refused)
                return new(MoveState.Refused, "The command stays in the foreground. " + answer.Error);

            // The end of its run no longer ends the command, so from here it becomes a job or is ended here.
            dispatch.Fence = fence;
            jobClaim = new(command.ExecutionId, claim.OwnerUserId, command.AgentId, claim.ConversationId, command.Text, "default", limitSeconds, Moved: true);
            try
            {
                if (running.Request.TryMoveTo(job.Token, ExecRuntimeClient.ReplyBudget(TimeSpan.FromSeconds(limitSeconds)))
                    && await SaveAsync(jobClaim, dispatch, claim.Id, reason, host) is { } receipt)
                    return new(MoveState.Moved, Receipt: receipt);
                return await EndAsync("The command was stopped together with its run.");
            }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Error))
                    logger.LogError(exception, "Command {ToolExecutionId} was stopped: its move to the background could not be saved", command.ExecutionId);
                return await EndAsync("The command was stopped because its move to the background could not be saved. It was not run again.");
            }
        }

        async Task<Move> EndAsync(string error)
        {
            cancellations.Cancel(command.ExecutionId);
            if (!await SettleAsync(dispatch.Lease!.Runtime, dispatch.Fence!, command.ExecutionId))
                return new(MoveState.Ended, error + " Harness could not confirm that its processes are gone.", Settled: false);
            // Its request was cancelled above; nothing is left to learn from how it ended.
            await ((Task)running.Execution).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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
        var capacity = await _scheduling.ReadCapacityAsync(ownerDb.Connection, null, ownerUserId, token);
        // It already runs, so a full lane does not hold it back; it is counted there from now on.
        return capacity.OwnerOutstanding < _scheduling.MaxOutstandingPerOwner ? null
            : $"The command stays in the foreground: you already have {capacity.OwnerOutstanding} background commands, and {_scheduling.MaxOutstandingPerOwner} is the most.";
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
    private async Task<string?> SaveAsync(ExecJobWorker.JobClaim job, ExecJobWorker.Dispatch dispatch, Guid run, string reason, CancellationToken token)
    {
        var receipt = Receipt(job, reason);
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
                timeout_policy, timeout_seconds, steer_on_complete, moved, status, created_at, started_at, stdout_path, stderr_path,
                execution_runtime_instance_id, execution_runtime_generation, execution_lifecycle_generation)
            SELECT @id, @owner, @agent, @conversation, @run, @id, @command, @policy, @timeout, true, true, 'running',
                started_at, started_at, @stdout, @stderr, @instance, @generation, @lifecycle
            FROM receipt;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("id", job.Id);
            command.Parameters.AddWithValue("owner", job.OwnerId);
            command.Parameters.AddWithValue("agent", job.AgentId);
            command.Parameters.AddWithValue("conversation", job.ConversationId);
            command.Parameters.AddWithValue("run", run);
            command.Parameters.AddWithValue("command", job.Command);
            command.Parameters.AddWithValue("policy", job.TimeoutPolicy);
            command.Parameters.AddWithValue("timeout", job.TimeoutSeconds);
            command.Parameters.AddWithValue("stdout", job.StdoutPath);
            command.Parameters.AddWithValue("stderr", job.StderrPath);
            command.Parameters.AddWithValue("instance", dispatch.Fence!.RuntimeInstanceId);
            command.Parameters.AddWithValue("generation", dispatch.Fence.Generation);
            command.Parameters.AddWithValue("lifecycle", dispatch.Lease!.Generation);
            command.Parameters.AddWithValue("receipt", receipt);
            if (await command.ExecuteNonQueryAsync(token) != 1) return null;
        }
        await ClaimCommit.CommitAsync(_connectionString, ownerDb,
            "SELECT started_at IS NOT NULL FROM exec_jobs WHERE id=@id FOR NO KEY UPDATE NOWAIT", job.Id, token);
        return receipt;
    }

    private static string Receipt(ExecJobWorker.JobClaim job, string reason) => ModelInputJson.Serialize(new
    {
        status = "running",
        background = true,
        job_id = job.Id,
        message = reason + " It was not restarted and is still running. Its result will arrive here by itself when it ends. "
            + "Continue with work that does not depend on it; otherwise end your turn with a short note. Do not poll, sleep or set a timer for it.",
        stdout_path = job.StdoutPath,
        stderr_path = job.StderrPath
    });
}
