using System.Runtime.ExceptionServices;

// The manual HTTP acknowledgement owns process-local work, not a durable queue.
// Four distinct scopes may prepare concurrently; duplicates/capacity are rejected
// before provider IO. The existing maintenance operation owns all durable proofs.
internal sealed class ManualConversationCompactionService : BackgroundService
{
    internal const int MaximumAdmissions = 4;
    private readonly object gate = new();
    private readonly Dictionary<(Guid Owner, Guid Conversation), Task<ConversationCompactionOutcome>> operations = [];
    // What each admitted operation came to, for the surface that started it: an operation can end without a compaction
    // row (nothing eligible, not needed, deferred), and then nothing else tells the user. Process-local like the
    // admission itself; bounded in count and age.
    internal const int MaximumReports = 64;
    internal static readonly TimeSpan ReportLifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<(Guid Owner, Guid Conversation), (ConversationCompactionOutcome Outcome, DateTime CompletedAt)> reports = [];
    private readonly TimeProvider time = TimeProvider.System;
    private TaskCompletionSource changed = NewSignal();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<Guid, Guid, ProviderConfig, CancellationToken, Task<ConversationCompactionOutcome>> compact;
    private readonly ILogger logger;
    private readonly OwnerWorkFence? ownerWork;
    private OwnedCancellationSignal? workLifetime;
    private bool accepting;

    internal ManualConversationCompactionService(
        Func<Guid, Guid, ProviderConfig, CancellationToken, Task<ConversationCompactionOutcome>> compact,
        ILogger logger, OwnerWorkFence? ownerWork = null)
    { this.compact = compact; this.logger = logger; this.ownerWork = ownerWork; }

    public ManualConversationCompactionService(ConversationCompactionMaintenance maintenance,
        ILogger<ManualConversationCompactionService> logger, OwnerWorkFence ownerWork)
        : this((owner, conversation, provider, token) => maintenance.CompactOrdinaryAsync(
            owner, conversation, provider, token, requireFailureSettlement: true), logger, ownerWork)
    { }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken);
        await ready.Task.WaitAsync(cancellationToken);
    }

    internal ManualCompactionAdmission TrySchedule(Guid owner, Guid conversation, ProviderConfig provider)
    {
        if (owner == Guid.Empty || conversation == Guid.Empty || !provider.VisibleTo(owner))
            throw new ArgumentException("Manual compaction requires an owned conversation/provider identity.");
        lock (gate)
        {
            if (!accepting) return ManualCompactionAdmission.Stopping;
            if (operations.ContainsKey((owner, conversation))) return ManualCompactionAdmission.Duplicate;
            if (operations.Count >= MaximumAdmissions) return ManualCompactionAdmission.Capacity;
            var token = workLifetime!.Token;
            reports.Remove((owner, conversation));
            // Registration precedes the asynchronous body. The task is retained
            // until its completion/fault is observed by the hosted supervisor.
            var registered = NewSignal();
            operations.Add((owner, conversation), Task.Run(async () =>
            {
                await registered.Task;
                OwnerWorkFence.Scope? fenced = null;
                try
                {
                    // Ends with the account's authority as well as its own time (spec 16.3), and starts only while the account has it.
                    fenced = ownerWork is null ? null : await ownerWork.EnterActiveAsync(owner, token);
                    return await compact(owner, conversation, provider, fenced?.Token ?? token);
                }
                // The fence ended it short of shutdown. The compaction settled what it had begun; an escaping
                // cancellation would read as a supervisor fault and stop the host. Any other cancellation is not the account's.
                catch (OperationCanceledException exception) when (!token.IsCancellationRequested
                    && (exception is OwnerWorkRefusedException || fenced?.Token.IsCancellationRequested == true))
                {
                    return new ConversationCompactionOutcome("deferred", "Its account can no longer run work.");
                }
                finally
                {
                    fenced?.Dispose();
                }
            }, CancellationToken.None));
            registered.TrySetResult();
            changed.TrySetResult();
            return ManualCompactionAdmission.Accepted;
        }
    }

    /// <summary>Whether the conversation's manual compaction is still running, and what its last one came to (null once
    /// it is older than <see cref="ReportLifetime"/> or was never run by this process).</summary>
    internal ManualCompactionState State(Guid owner, Guid conversation)
    {
        lock (gate)
        {
            var running = operations.ContainsKey((owner, conversation));
            if (running || !reports.TryGetValue((owner, conversation), out var report)) return new(running, null);
            if (time.GetUtcNow().UtcDateTime - report.CompletedAt <= ReportLifetime) return new(false, report.Outcome);
            reports.Remove((owner, conversation));
            return new(false, null);
        }
    }

    // Caller holds the gate.
    private void Report((Guid Owner, Guid Conversation) key, ConversationCompactionOutcome outcome)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var expired in reports.Where(report => now - report.Value.CompletedAt > ReportLifetime).Select(report => report.Key).ToArray())
            reports.Remove(expired);
        if (reports.Count >= MaximumReports && !reports.ContainsKey(key))
            reports.Remove(reports.MinBy(report => report.Value.CompletedAt).Key);
        // The usage figures stay with the report: a channel's /compact that reads it after the operation ended says them.
        reports[key] = (new(outcome.Status, TextBounds.BoundDiagnostic(outcome.Reason, 1000), UsageBefore: outcome.UsageBefore,
            UsageAfter: outcome.UsageAfter, UsageUnit: outcome.UsageUnit), now);
    }

    /// <summary>The admitted compaction of this conversation, while the supervisor still holds it; a waiter only observes it.</summary>
    internal Task<ConversationCompactionOutcome>? Operation(Guid owner, Guid conversation)
    {
        lock (gate) return operations.GetValueOrDefault((owner, conversation));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lifetime = new OwnedCancellationSignal(stoppingToken);
        lock (gate) { workLifetime = lifetime; accepting = !stoppingToken.IsCancellationRequested; }
        ready.TrySetResult();
        var failures = new List<Exception>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                KeyValuePair<(Guid Owner, Guid Conversation), Task<ConversationCompactionOutcome>>[] completed;
                Task[] pending;
                lock (gate)
                {
                    if (changed.Task.IsCompleted) changed = NewSignal();
                    completed = operations.Where(operation => operation.Value.IsCompleted).ToArray();
                    pending = operations.Values.Cast<Task>()
                        .Append(changed.Task).ToArray();
                }
                foreach (var operation in completed)
                {
                    // Observe before freeing admission. A fault must not be
                    // replaced by another task under the same identity.
                    var result = await operation.Value;
                    if (result.Status == "failed" && logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning("Manual conversation compaction failed for {ConversationId}: {Reason}",
                            operation.Key.Conversation, TextBounds.BoundDiagnostic(result.Reason, 1000));
                    lock (gate)
                    {
                        operations.Remove(operation.Key);
                        Report(operation.Key, result);
                    }
                }
                // Observe the actual task completion, not a body's finally that
                // can signal just before its Task becomes terminal.
                await Task.WhenAny(pending).WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception failure) { failures.Add(failure); }
        finally
        {
            Task<ConversationCompactionOutcome>[] owned;
            lock (gate) { accepting = false; owned = operations.Values.ToArray(); }
            try { lifetime.Cancel(); }
            catch (Exception failure) { failures.Add(failure); }
            var joined = Task.WhenAll(owned);
            try { await joined; }
            catch (OperationCanceledException) when (lifetime.Token.IsCancellationRequested && joined.Exception is null) { }
            catch (Exception failure)
            {
                // Task.WhenAll has already joined every owner, including when
                // several fail. Preserve all unexpected settlement/storage faults.
                foreach (var item in (IEnumerable<Exception>?)joined.Exception?.InnerExceptions ?? [failure])
                    if (!failures.Contains(item)) failures.Add(item);
            }
            lock (gate) { operations.Clear(); workLifetime = null; }
            lifetime.Dispose();
        }
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException("Manual compaction failed and all admitted work was joined.", failures);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (gate) accepting = false;
        // The hosting timeout is not evidence that provider work settled. Keep
        // owned lifetimes until the stopped supervisor joins every admitted task.
        await base.StopAsync(CancellationToken.None);
        if (ExecuteTask is not null) await ExecuteTask;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal enum ManualCompactionAdmission { Accepted, Duplicate, Capacity, Stopping }

internal sealed class CompactionFailureSettlementException(Exception primary, Exception settlement)
    : AggregateException("Compaction failed and its required failure settlement could not be confirmed; no write was replayed.", primary, settlement);

internal enum ManualCompactionStartStatus { Accepted, NotFound, ProviderDisabled, Busy, Pending, Duplicate, Capacity, Stopping }

/// <summary>GET /api/conversations/{id}/compactions/manual: the caller's manual compaction of the conversation.</summary>
internal sealed record ManualCompactionState(bool Running, ConversationCompactionOutcome? Outcome);

// The owner-checked start of a manual compaction, shared by the HTTP route and /compact.
internal static class ManualCompactionStart
{
    internal static async Task<ManualCompactionStartStatus> StartAsync(
        string connectionString,
        ManualConversationCompactionService manualCompaction,
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.id, p.name, p.type, p.base_url, c.selected_model,
                   p.request_timeout_seconds, p.enabled, p.display_order,
                   p.embedding_dimensions, p.configuration::text,
                   EXISTS (SELECT 1 FROM runs WHERE conversation_id=c.id
                       AND owner_user_id=c.owner_user_id AND status IN ('queued','running')),
                   EXISTS (SELECT 1 FROM conversation_compactions WHERE conversation_id=c.id
                       AND owner_user_id=c.owner_user_id AND trigger_run_id IS NULL AND status='pending')
            FROM conversations c
            INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE c.id=@conversation AND c.owner_user_id=@owner;
            """;
        ProviderConfig provider;
        await using (var connection = new Npgsql.NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ManualCompactionStartStatus.NotFound;
            if (!reader.GetBoolean(6)) return ManualCompactionStartStatus.ProviderDisabled;
            if (reader.GetBoolean(10)) return ManualCompactionStartStatus.Busy;
            if (reader.GetBoolean(11)) return ManualCompactionStartStatus.Pending;
            provider = new ProviderConfig(
                reader.GetGuid(0), ownerUserId, reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : new Uri(reader.GetString(3)), reader.GetString(4),
                TimeSpan.FromSeconds(reader.GetInt32(5)), true, reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8),
                reader.IsDBNull(9) ? "{}" : reader.GetString(9));
        }
        return manualCompaction.TrySchedule(ownerUserId, conversationId, provider) switch
        {
            ManualCompactionAdmission.Accepted => ManualCompactionStartStatus.Accepted,
            ManualCompactionAdmission.Duplicate => ManualCompactionStartStatus.Duplicate,
            ManualCompactionAdmission.Capacity => ManualCompactionStartStatus.Capacity,
            _ => ManualCompactionStartStatus.Stopping
        };
    }
}
