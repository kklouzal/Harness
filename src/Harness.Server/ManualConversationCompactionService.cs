using System.Runtime.ExceptionServices;

// The manual HTTP acknowledgement owns process-local work, not a durable queue.
// Four distinct scopes may prepare concurrently; duplicates/capacity are rejected
// before provider IO. The existing maintenance operation owns all durable proofs.
internal sealed class ManualConversationCompactionService : BackgroundService
{
    internal const int MaximumAdmissions = 4;
    private readonly object gate = new();
    private readonly Dictionary<(Guid Owner, Guid Conversation), Task<ConversationCompactionOutcome>> operations = [];
    private TaskCompletionSource changed = NewSignal();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<Guid, Guid, ProviderConfig, CancellationToken, Task<ConversationCompactionOutcome>> compact;
    private readonly ILogger logger;
    private OwnedCancellationSignal? workLifetime;
    private bool accepting;

    internal ManualConversationCompactionService(
        Func<Guid, Guid, ProviderConfig, CancellationToken, Task<ConversationCompactionOutcome>> compact,
        ILogger logger)
    { this.compact = compact; this.logger = logger; }

    public ManualConversationCompactionService(ConversationCompactionMaintenance maintenance,
        ILogger<ManualConversationCompactionService> logger)
        : this((owner, conversation, provider, token) => maintenance.CompactOrdinaryAsync(
            owner, conversation, provider, token, requireFailureSettlement: true), logger)
    { }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken);
        await ready.Task.WaitAsync(cancellationToken);
    }

    internal ManualCompactionAdmission TrySchedule(Guid owner, Guid conversation, ProviderConfig provider)
    {
        if (owner == Guid.Empty || conversation == Guid.Empty || provider.OwnerUserId != owner)
            throw new ArgumentException("Manual compaction requires an owned conversation/provider identity.");
        lock (gate)
        {
            if (!accepting) return ManualCompactionAdmission.Stopping;
            if (operations.ContainsKey((owner, conversation))) return ManualCompactionAdmission.Duplicate;
            if (operations.Count >= MaximumAdmissions) return ManualCompactionAdmission.Capacity;
            var token = workLifetime!.Token;
            // Registration precedes the asynchronous body. The task is retained
            // until its completion/fault is observed by the hosted supervisor.
            var registered = NewSignal();
            operations.Add((owner, conversation), Task.Run(async () =>
            {
                await registered.Task;
                return await compact(owner, conversation, provider, token);
            }, CancellationToken.None));
            registered.TrySetResult();
            changed.TrySetResult();
            return ManualCompactionAdmission.Accepted;
        }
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
                    lock (gate) operations.Remove(operation.Key);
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
