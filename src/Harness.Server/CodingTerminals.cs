using Npgsql;

/// <summary>
/// Project terminals (docs/coding.md#project-terminals): user-owned PTYs in a coding
/// conversation's worktree, under the sandbox descriptor of the conversation's mode when the
/// terminal starts (Plan: read-only worktree) and with the agent exec environment. Each terminal
/// is its own exec-runtime scope (its ID), never a run's, so closing it fences, closes and joins
/// exactly that PTY. Output uses window retention, so a long session keeps its newest output.
///
/// A <c>coding_terminals</c> row exists from admission until confirmed cleanup; it is the guard
/// that mode switches, rewinds, deletion and worktree removal read under the conversation lock
/// that admission also takes. Live state (session ID, viewers, activity) is in this process only:
/// terminals do not survive a server restart or the end of a Pod generation. Each terminal holds its own
/// runtime lease, so an open one pins the Pod. A generation closes its PTYs when it connects and removes
/// that owner's rows (<see cref="OwnerGenerationRecovery"/>), and <see cref="RecoverAsync"/> removes those of
/// owners with no generation; a generation that ends under a terminal is observed by the sweep and settled.
/// Deny rules do not apply: they guard agent tool calls, and the user types this input. The sandbox does apply.
/// </summary>
internal sealed class CodingTerminalService(
    CodingStore store,
    IOwnerRuntimes owners,
    ServerRecoveryReadiness recovery,
    TimeProvider clock,
    ILogger<CodingTerminalService> logger,
    AssistantDeltaBroadcaster? broadcaster = null)
{
    internal const int PerConversationLimit = 2;
    internal const int MaxInputBytes = ExecInteractiveTool.MaxInputBytes;
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// An interactive Bash with the exec environment (no profile or rc files, like agent exec);
    /// the prompt shows the directory relative to the worktree.
    /// </summary>
    internal const string ShellCommand =
        "export HARNESS_TERMINAL_ROOT=\"$PWD\" PS1='${PWD/#\"$HARNESS_TERMINAL_ROOT\"/.} \\$ '; " +
        "exec /bin/bash --noprofile --norc -i";

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private enum TerminalState { Starting, Open, Unsettled }

    private sealed class Entry(OwnerRuntimeLease lease, Guid id, Guid owner, Guid conversation, Guid project, Guid agent, CodingMode mode, DateTime createdAt)
    {
        internal OwnerRuntimeLease Lease { get; } = lease;
        internal Guid Id { get; } = id;
        internal Guid OwnerUserId { get; } = owner;
        internal Guid ConversationId { get; } = conversation;
        internal Guid ProjectId { get; } = project;
        internal Guid AgentId { get; } = agent;
        internal CodingMode Mode { get; } = mode;
        internal DateTime CreatedAt { get; } = createdAt;
        // Mutable fields are guarded by the service gate.
        internal TerminalState State = TerminalState.Starting;
        internal Guid? SessionId;
        internal string? CleanupError;
        internal int Viewers;
        internal DateTimeOffset LastActivity;
        internal bool EndObserved;
        internal Task<bool>? Settlement;
        internal ExecRootDescriptor Root => ExecRootDescriptor.Worktree(OwnerUserId, AgentId, ProjectId, ConversationId, Mode);
    }

    /// <summary>
    /// Removes the previous server lifetime's rows of owners with no generation, whose PTYs are certainly gone,
    /// then admits terminals. An owner with a generation keeps its rows until that generation's recovery
    /// closes those PTYs or its termination is proved. Needs no live runtime. Terminals are refused until it succeeds, so it is
    /// retried each <see cref="SweepInterval"/>.
    /// </summary>
    internal async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await recovery.WaitAsync(cancellationToken);
        while (true)
        {
            try
            {
                await RemoveStoppedOwnersRowsAsync(cancellationToken);
                break;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Project terminals of the previous server lifetime could not be recovered; it will be retried");
                await Task.Delay(SweepInterval, clock, cancellationToken);
            }
        }
        _ready.TrySetResult();
    }

    private async Task RemoveStoppedOwnersRowsAsync(CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(store.ConnectionString, cancellationToken))
        {
            if ((await owners.GetStatusAsync(owner, cancellationToken)).State != OwnerRuntimeStates.Stopped) continue;
            await using var ownerDb = await store.ScopeAsync(owner, cancellationToken);
            await using var command = new NpgsqlCommand("DELETE FROM coding_terminals WHERE owner_user_id = @owner;", ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            removed += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (removed > 0 && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Removed {Count} project terminal row(s) of the previous server lifetime", removed);
    }

    private void EnsureReady()
    {
        if (!_ready.Task.IsCompletedSuccessfully)
            throw new CodingTerminalUnavailableException("Project terminals are unavailable until execution-runtime recovery completes.");
    }

    internal async Task<CodingTerminalView> CreateAsync(CodingBranch branch, int columns, int rows, CancellationToken cancellationToken)
    {
        EnsureReady();
        // Ended sessions still hold a slot until settled; settle them first so they do not count.
        await ReconcileAsync(branch.OwnerUserId, branch.ConversationId, cancellationToken);
        var id = Guid.NewGuid();
        // Before admission: a generation's start removes its owner's older rows, so a row must only exist under a Ready one.
        var lease = await owners.AcquireAsync(branch.OwnerUserId, OwnerRuntimePurpose.Terminal, cancellationToken);
        Guid agent;
        CodingMode mode;
        try { (agent, mode) = await AdmitAsync(branch, id, cancellationToken); }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
        var entry = new Entry(lease, id, branch.OwnerUserId, branch.ConversationId, branch.ProjectId, agent, mode, DateTime.UtcNow);
        lock (_gate) _entries.Add(id, entry);
        Notify(entry);
        string failure;
        try
        {
            var started = await entry.Lease.Runtime.StartWindowedInteractiveAsync(entry.Root, id, ShellCommand, rows, columns, cancellationToken);
            var summary = started.SessionId is { } sessionId && started.Status == "running"
                ? await SummaryAsync(entry, sessionId, cancellationToken) : null;
            if (summary is { Retention: InteractiveRetention.Window, Status: "running" })
            {
                lock (_gate)
                {
                    entry.SessionId = summary.SessionId;
                    entry.State = TerminalState.Open;
                    entry.LastActivity = clock.GetUtcNow();
                }
                Notify(entry);
                return View(entry, summary);
            }
            failure = summary is not null && summary.Retention != InteractiveRetention.Window
                ? "The execution runtime does not support project terminals; it needs the execution image that matches this server."
                : started.Error ?? "The terminal shell ended while starting.";
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            failure = exception is NotSupportedException
                ? "The execution runtime does not support project terminals."
                : "The terminal could not be started: " + TextBounds.BoundDiagnostic(exception.Message, 300);
        }
        catch (OperationCanceledException)
        {
            // The start may have reached the runtime; its scope is closed and joined either way.
            await SettleAsync(entry);
            throw;
        }
        var settled = await SettleAsync(entry);
        throw settled
            ? new CodingConflictException(failure)
            : new CodingTerminalUnavailableException(failure + " Its cleanup is unconfirmed and is retried.");
    }

    /// <summary>
    /// Admission under the conversation lock that mode switches and rewinds take: reads the
    /// mode the terminal runs under, enforces the per-conversation limit and inserts the row.
    /// </summary>
    private async Task<(Guid Agent, CodingMode Mode)> AdmitAsync(CodingBranch branch, Guid id, CancellationToken cancellationToken)
    {
        await using var ownerDb = await store.BeginAsync(branch.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        Guid agent;
        CodingMode mode;
        // Locked first, on its own: an admission that waited here must see the terminal another one added, or the removal or git
        // work that claimed the worktree.
        await using (var fence = new NpgsqlCommand("""
            SELECT 1 FROM coding_conversations cc JOIN conversations c ON c.id = cc.conversation_id AND c.owner_user_id = cc.owner_user_id
            WHERE cc.conversation_id = @id AND cc.owner_user_id = @owner FOR UPDATE OF cc, c;
            """, connection, transaction))
        {
            fence.Parameters.AddWithValue("id", branch.ConversationId);
            fence.Parameters.AddWithValue("owner", branch.OwnerUserId);
            await fence.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var read = new NpgsqlCommand("""
            SELECT c.agent_id, cc.mode, b.status, b.worktree_state,
                (SELECT count(*)::int FROM coding_terminals t WHERE t.conversation_id = cc.conversation_id),
                cc.git_operation_id IS NOT NULL OR p.renaming_default_branch IS NOT NULL
            FROM coding_conversations cc
            JOIN projects p ON p.id = cc.project_id
            JOIN conversations c ON c.id = cc.conversation_id AND c.owner_user_id = cc.owner_user_id
            JOIN project_branches b ON b.conversation_id = cc.conversation_id
            WHERE cc.conversation_id = @id AND cc.owner_user_id = @owner;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("id", branch.ConversationId);
            read.Parameters.AddWithValue("owner", branch.OwnerUserId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException("Coding conversation was not found.");
            agent = reader.GetGuid(0);
            mode = CodingModes.Parse(reader.GetString(1));
            if (reader.GetString(2) != "active" || reader.GetString(3) != "present")
                throw new CodingConflictException("Terminals need the conversation's live worktree; this branch is merged, abandoned or has no worktree.");
            if (reader.GetBoolean(5))
                throw new CodingConflictException("The conversation's files are being rewound or its project's default branch renamed; retry in a moment.");
            if (reader.GetInt32(4) >= PerConversationLimit)
                throw new CodingConflictException(
                    $"This conversation already has {PerConversationLimit} open terminals; close one before opening another.");
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO coding_terminals(id, owner_user_id, conversation_id, agent_id, mode)
            VALUES (@id, @owner, @conversation, @agent, @mode);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", branch.OwnerUserId);
            insert.Parameters.AddWithValue("conversation", branch.ConversationId);
            insert.Parameters.AddWithValue("agent", agent);
            insert.Parameters.AddWithValue("mode", CodingModes.Name(mode));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return (agent, mode);
    }

    internal async Task<IReadOnlyList<CodingTerminalView>> ListAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        EnsureReady();
        var entries = Snapshot(entry => entry.OwnerUserId == ownerUserId && entry.ConversationId == conversationId);
        var views = new List<CodingTerminalView>(entries.Length);
        foreach (var entry in entries.OrderBy(entry => entry.CreatedAt))
        {
            InteractiveSessionSummary? session = null;
            if (ReadSessionId(entry) is { } sessionId
                && (session = await SummaryAsync(entry, sessionId, cancellationToken)) is null
                && await SettleAsync(entry))
                continue; // The runtime no longer has it (it restarted): settled, so not listed.
            views.Add(View(entry, session));
        }
        return views;
    }

    internal Task InputAsync(Guid ownerUserId, Guid conversationId, Guid terminalId, byte[] data, CancellationToken cancellationToken)
    {
        if (data.Length is 0 or > MaxInputBytes)
            throw new ArgumentException($"data must decode to 1 to {MaxInputBytes} bytes.");
        return InteractAsync(ownerUserId, conversationId, terminalId,
            sessionId => new("interact", null, sessionId, null, Convert.ToHexString(data), false, 0, null, null), cancellationToken);
    }

    internal Task ResizeAsync(Guid ownerUserId, Guid conversationId, Guid terminalId, int columns, int rows,
        CancellationToken cancellationToken) =>
        InteractAsync(ownerUserId, conversationId, terminalId,
            sessionId => new("interact", null, sessionId, null, null, false, 0, rows, columns), cancellationToken);

    private async Task InteractAsync(Guid ownerUserId, Guid conversationId, Guid terminalId,
        Func<Guid, ExecInteractiveTool.Arguments> arguments, CancellationToken cancellationToken)
    {
        EnsureReady();
        var entry = Require(ownerUserId, conversationId, terminalId);
        var sessionId = ReadSessionId(entry) ?? throw new CodingConflictException("The terminal is not running.");
        if (GenerationEnded(entry)) throw new CodingConflictException("The terminal ended with its execution environment.");
        var result = await entry.Lease.Runtime.ExecuteInteractiveAsync(entry.Root, entry.Id, arguments(sessionId), null, cancellationToken);
        owners.MarkActivity(ownerUserId);
        if (result.Status == "execution_failed")
            throw new CodingConflictException(result.Error ?? "The terminal did not accept the request.");
        lock (_gate) entry.LastActivity = clock.GetUtcNow();
    }

    /// <summary>
    /// Closes one terminal; an unconfirmed cleanup throws <see cref="CodingTerminalUnavailableException"/>
    /// (the row stays and is retried).
    /// </summary>
    internal async Task CloseAsync(Guid ownerUserId, Guid conversationId, Guid terminalId)
    {
        EnsureReady();
        var entry = Require(ownerUserId, conversationId, terminalId);
        if (!await SettleAsync(entry))
            throw new CodingTerminalUnavailableException("The terminal's cleanup could not be confirmed; it is retried, and its row blocks rewinds until then.");
    }

    /// <summary>
    /// Closes the conversation's terminals (all, or the given ones), for deletion and the switch
    /// to Plan mode. True when every one was confirmed closed.
    /// </summary>
    internal async Task<bool> CloseConversationAsync(Guid ownerUserId, Guid conversationId, IReadOnlyCollection<Guid>? terminals = null)
    {
        var entries = Snapshot(entry => entry.OwnerUserId == ownerUserId && entry.ConversationId == conversationId
                                        && (terminals is null || terminals.Contains(entry.Id)));
        var settled = await Task.WhenAll(entries.Select(SettleAsync));
        return settled.All(value => value);
    }

    /// <summary>Closes the terminals of an agent's conversations (or scoped to the agent), for agent deletion.</summary>
    internal async Task<bool> CloseAgentAsync(Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid>();
        await using (var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT t.id FROM coding_terminals t JOIN conversations c ON c.id = t.conversation_id
            WHERE t.owner_user_id = @owner AND (t.agent_id = @agent OR c.agent_id = @agent);
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("agent", agentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        }
        var entries = Snapshot(entry => entry.OwnerUserId == ownerUserId && (entry.AgentId == agentId || ids.Contains(entry.Id)));
        var settled = await Task.WhenAll(entries.Select(SettleAsync));
        return settled.All(value => value);
    }

    /// <summary>Ends every terminal this owner has in this process, when the account loses its authority (spec 16.3).</summary>
    internal async Task<bool> CloseOwnerAsync(Guid ownerUserId)
    {
        var settled = await Task.WhenAll(Snapshot(entry => entry.OwnerUserId == ownerUserId).Select(SettleAsync));
        return settled.All(value => value);
    }

    /// <summary>
    /// The SSE stream of one terminal in the run-scoped observer's frame format
    /// (<see cref="InteractiveTerminalEvents"/>), with window offsets. An attached stream keeps
    /// the terminal from idling out.
    /// </summary>
    internal async Task StreamAsync(Guid ownerUserId, Guid conversationId, Guid terminalId, HttpContext context,
        IHostApplicationLifetime lifetime, ILoggerFactory loggers)
    {
        if (!InteractiveTerminalEvents.TryReadOffset(context.Request, InteractiveTerminalEvents.MaxWindowOffset, out var offset))
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status400BadRequest,
                $"Terminal output offset must be a whole number from 0 to {InteractiveTerminalEvents.MaxWindowOffset}.");
            return;
        }
        Entry? entry;
        lock (_gate) _entries.TryGetValue(terminalId, out entry);
        if (entry is null || entry.OwnerUserId != ownerUserId || entry.ConversationId != conversationId
            || ReadSessionId(entry) is not { } sessionId)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound, "Terminal was not found in this conversation.");
            return;
        }
        lock (_gate) entry.Viewers++;
        try
        {
            await InteractiveTerminalEvents.StreamSessionAsync(context, lifetime, entry.Lease.Runtime, loggers, entry.AgentId, entry.Id,
                sessionId, offset, window: true);
        }
        finally
        {
            lock (_gate)
            {
                entry.Viewers--;
                entry.LastActivity = clock.GetUtcNow();
            }
        }
    }

    /// <summary>
    /// One maintenance pass: retries unconfirmed cleanup, settles terminals whose shell ended
    /// (once no stream is attached, or one pass after the end was observed) or whose session the
    /// runtime no longer has (it restarted), and closes terminals idle for
    /// <see cref="IdleTimeout"/> (no input and no attached stream).
    /// </summary>
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (!_ready.Task.IsCompletedSuccessfully) return;
        foreach (var entry in Snapshot(_ => true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TerminalState state;
            Guid? sessionId;
            lock (_gate)
            {
                state = entry.State;
                sessionId = entry.SessionId;
            }
            if (state == TerminalState.Starting) continue;
            if (state == TerminalState.Unsettled || sessionId is null)
            {
                await SettleAsync(entry);
                continue;
            }
            InteractiveSessionSummary? summary;
            try { summary = await SummaryAsync(entry, sessionId.Value, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Project terminal {TerminalId} state could not be read", entry.Id);
                continue;
            }
            bool settle;
            lock (_gate)
            {
                if (summary is null) settle = true;
                else if (summary.Status != "running")
                {
                    settle = entry.Viewers == 0 || entry.EndObserved;
                    entry.EndObserved = true;
                }
                else settle = entry.Viewers == 0 && clock.GetUtcNow() - entry.LastActivity >= IdleTimeout;
            }
            if (settle) await SettleAsync(entry);
        }
    }

    private async Task ReconcileAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        foreach (var entry in Snapshot(entry => entry.OwnerUserId == ownerUserId && entry.ConversationId == conversationId))
        {
            var sessionId = ReadSessionId(entry);
            var unsettled = false;
            lock (_gate) unsettled = entry.State == TerminalState.Unsettled;
            if (unsettled || sessionId is not null
                && await SummaryAsync(entry, sessionId.Value, cancellationToken) is not { Status: "running" })
                await SettleAsync(entry);
        }
    }

    private Task<bool> SettleAsync(Entry entry)
    {
        lock (_gate) return entry.Settlement ??= SettleCoreAsync(entry);
    }

    /// <summary>
    /// Fences, closes and joins the terminal's scope, then removes its row. Not cancellable: a
    /// started close is observed to its confirmed or failed end. Failure keeps the row (with its
    /// error) and the entry for the next sweep.
    /// </summary>
    private async Task<bool> SettleCoreAsync(Entry entry)
    {
        await Task.Yield();
        string? failure = null;
        try
        {
            if (!GenerationEnded(entry)) await entry.Lease.Runtime.CloseInteractiveSessionsAsync(entry.AgentId, entry.Id, CancellationToken.None);
            // Its PTY cannot be asked any more. The row stays until that generation is proved terminated.
            else if ((await owners.GetStatusAsync(entry.OwnerUserId, CancellationToken.None)).Generation == entry.Lease.Generation)
                failure = "Terminal cleanup is unconfirmed: its execution environment has not been confirmed stopped.";
        }
        catch (Exception exception)
        {
            failure = "Terminal cleanup is unconfirmed: " + TextBounds.BoundDiagnostic(exception.Message, 400);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Project terminal {TerminalId} cleanup is unconfirmed", entry.Id);
        }
        try
        {
            await using var ownerDb = await store.ScopeAsync(entry.OwnerUserId, CancellationToken.None);
            var connection = ownerDb.Connection;
            await using var command = failure is null
                ? new NpgsqlCommand("DELETE FROM coding_terminals WHERE id = @id;", connection)
                : new NpgsqlCommand("UPDATE coding_terminals SET cleanup_error = @error WHERE id = @id;", connection);
            command.Parameters.AddWithValue("id", entry.Id);
            if (failure is not null) command.Parameters.AddWithValue("error", failure);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            failure ??= "The terminal closed, but its record could not be removed; it is retried.";
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Project terminal {TerminalId} row could not be updated", entry.Id);
        }
        lock (_gate)
        {
            entry.Settlement = null;
            if (failure is null)
            {
                _entries.Remove(entry.Id);
                _ = entry.Lease.DisposeAsync();
            }
            else
            {
                entry.State = TerminalState.Unsettled;
                entry.SessionId = null;
                entry.CleanupError = failure;
            }
        }
        Notify(entry);
        return failure is null;
    }

    // Live handles do not survive a generation: a terminal whose lease is not the owner's running runtime has ended.
    private bool GenerationEnded(Entry entry) => !ReferenceEquals(owners.TryRunning(entry.OwnerUserId), entry.Lease.Runtime);

    private async Task<InteractiveSessionSummary?> SummaryAsync(Entry entry, Guid sessionId, CancellationToken cancellationToken) =>
        GenerationEnded(entry) ? null
            : (await entry.Lease.Runtime.ListInteractiveSessionsAsync(entry.AgentId, entry.Id, cancellationToken))
                .SingleOrDefault(session => session.SessionId == sessionId);

    private Entry Require(Guid ownerUserId, Guid conversationId, Guid terminalId)
    {
        lock (_gate)
            return _entries.TryGetValue(terminalId, out var entry) && entry.OwnerUserId == ownerUserId
                                                                     && entry.ConversationId == conversationId
                ? entry
                : throw new KeyNotFoundException("Terminal was not found in this conversation.");
    }

    private Guid? ReadSessionId(Entry entry)
    {
        lock (_gate) return entry.State == TerminalState.Open ? entry.SessionId : null;
    }

    private Entry[] Snapshot(Func<Entry, bool> predicate)
    {
        lock (_gate) return _entries.Values.Where(predicate).ToArray();
    }

    // A view is "open" exactly when it carries the runtime's session: a session read while the
    // entry stopped being open (a close or failed cleanup meanwhile) is not attached.
    private CodingTerminalView View(Entry entry, InteractiveSessionSummary? session)
    {
        lock (_gate)
        {
            var open = entry.State == TerminalState.Open && session is not null;
            return new(entry.Id, CodingModes.Name(entry.Mode), entry.Mode == CodingMode.Plan,
                open ? "open" : entry.State is TerminalState.Starting or TerminalState.Open ? "starting" : "unsettled",
                entry.CreatedAt, entry.CleanupError, open ? new(session!.SessionId, session.Status,
                    session.ExitCode, session.OutputBytes, session.Rows, session.Columns, session.StartedAt, session.CompletedAt,
                    session.Error) : null);
        }
    }

    private void Notify(Entry entry) => broadcaster?.NotifyDurableStateChanged(entry.OwnerUserId, entry.ConversationId);
}

internal sealed record CodingTerminalView(Guid Id, string Mode, bool ReadOnly, string State, DateTime CreatedAt,
    string? CleanupError, CodingTerminalSession? Session);

internal sealed record CodingTerminalSession(Guid SessionId, string Status, int? ExitCode, long OutputBytes, int Rows, int Columns,
    DateTime StartedAt, DateTime? CompletedAt, string? Error);

/// <summary>The terminal runtime or a cleanup is unavailable or unconfirmed (503); state was retained.</summary>
internal sealed class CodingTerminalUnavailableException(string message) : Exception(message);

/// <summary>Runs <see cref="CodingTerminalService.RecoverAsync"/> after startup recovery, then sweeps.</summary>
internal sealed class CodingTerminalSweeper(CodingTerminalService terminals, DatabaseInitializationReadiness database,
    TimeProvider clock, ILogger<CodingTerminalSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await database.WaitAsync(stoppingToken);
            await terminals.RecoverAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(CodingTerminalService.SweepInterval, clock, stoppingToken);
                try { await terminals.SweepAsync(stoppingToken); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (logger.IsEnabled(LogLevel.Error)) logger.LogError(exception, "Project terminal sweep failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown: RunWorker's startup recovery closes every PTY on the next start.
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(exception, "Project terminals are unavailable: startup recovery failed");
        }
    }
}

/// <summary>Project terminal API (docs/api.md "Project terminals").</summary>
internal static class CodingTerminalEndpoints
{
    internal sealed record CreateRequest(int? Columns, int? Rows);

    internal sealed record InputRequest(string? Data);

    internal sealed record ResizeRequest(int? Columns, int? Rows);

    internal static void MapCodingTerminals(this WebApplication app)
    {
        const string root = "/api/conversations/{conversationId:guid}/terminals";
        app.MapGet(root, ListAsync);
        app.MapPost(root, CreateAsync);
        app.MapPost(root + "/{terminalId:guid}/input", InputAsync);
        app.MapPost(root + "/{terminalId:guid}/resize", ResizeAsync);
        app.MapDelete(root + "/{terminalId:guid}", CloseAsync);
        app.MapGet(root + "/{terminalId:guid}/events", StreamAsync);
    }

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (CodingTerminalUnavailableException exception) { return Results.Json(new { error = exception.Message }, statusCode: 503); }
        catch (OwnerRuntimeUnavailableException exception) { return Results.Json(new { error = exception.Message, code = exception.Code }, statusCode: 503); }
        catch (CodingConflictException exception) { return Results.Conflict(new { error = exception.Message }); }
        catch (CodingWorktreeUnavailableException exception) { return CodingEndpoints.WorktreeUnavailable(exception); }
        catch (KeyNotFoundException exception) { return Results.NotFound(new { error = exception.Message }); }
        catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        catch (GitOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException
                                              or System.Text.Json.JsonException or NotSupportedException)
        {
            // The request may have reached the runtime; nothing is replayed.
            return Results.Json(new { error = "The execution runtime is unavailable: " + TextBounds.BoundDiagnostic(exception.Message, 300) },
                statusCode: 503);
        }
    }

    private static bool ValidDimensions(int? columns, int? rows, out int validColumns, out int validRows)
    {
        validColumns = columns ?? ExecInteractiveTool.DefaultColumns;
        validRows = rows ?? ExecInteractiveTool.DefaultRows;
        return validColumns is >= ExecInteractiveTool.MinimumDimension and <= ExecInteractiveTool.MaximumDimension
               && validRows is >= ExecInteractiveTool.MinimumDimension and <= ExecInteractiveTool.MaximumDimension;
    }

    private const string DimensionError = "columns and rows must be whole numbers from 1 to 500.";

    private static Task<IResult> ListAsync(Guid conversationId, CodingTerminalService terminals, CurrentIdentity identity,
        CancellationToken cancellationToken) => GuardAsync(async () =>
        Results.Ok(await terminals.ListAsync(identity.User.Id, conversationId, cancellationToken)));

    private static Task<IResult> CreateAsync(Guid conversationId, CreateRequest? request, CodingService coding,
        CodingTerminalService terminals, CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (!ValidDimensions(request?.Columns, request?.Rows, out var columns, out var rows))
            return Results.BadRequest(new { error = DimensionError });
        var branch = await coding.RequireLiveBranchAsync(identity.User.Id, conversationId, cancellationToken);
        var view = await terminals.CreateAsync(branch, columns, rows, cancellationToken);
        return Results.Created($"/api/conversations/{conversationId}/terminals/{view.Id}", view);
    });

    private static Task<IResult> InputAsync(Guid conversationId, Guid terminalId, InputRequest request,
        CodingTerminalService terminals, CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var buffer = new byte[CodingTerminalService.MaxInputBytes];
        if (request.Data is not { Length: > 0 and <= (CodingTerminalService.MaxInputBytes + 2) / 3 * 4 } data
            || !Convert.TryFromBase64String(data, buffer, out var length) || length == 0)
            return Results.BadRequest(new { error = $"data must be base64 of 1 to {CodingTerminalService.MaxInputBytes} bytes." });
        await terminals.InputAsync(identity.User.Id, conversationId, terminalId, buffer[..length], cancellationToken);
        return Results.NoContent();
    });

    private static Task<IResult> ResizeAsync(Guid conversationId, Guid terminalId, ResizeRequest request,
        CodingTerminalService terminals, CurrentIdentity identity, CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        if (request.Columns is null || request.Rows is null
            || !ValidDimensions(request.Columns, request.Rows, out var columns, out var rows))
            return Results.BadRequest(new { error = DimensionError });
        await terminals.ResizeAsync(identity.User.Id, conversationId, terminalId, columns, rows, cancellationToken);
        return Results.NoContent();
    });

    private static Task<IResult> CloseAsync(Guid conversationId, Guid terminalId, CodingTerminalService terminals,
        CurrentIdentity identity) => GuardAsync(async () =>
    {
        // Not bound to the request: a started close is joined to its confirmed or failed end.
        await terminals.CloseAsync(identity.User.Id, conversationId, terminalId);
        return Results.NoContent();
    });

    private static Task StreamAsync(Guid conversationId, Guid terminalId, HttpContext context, CodingTerminalService terminals,
        CurrentIdentity identity, IHostApplicationLifetime lifetime, ILoggerFactory loggers) =>
        terminals.StreamAsync(identity.User.Id, conversationId, terminalId, context, lifetime, loggers);
}
