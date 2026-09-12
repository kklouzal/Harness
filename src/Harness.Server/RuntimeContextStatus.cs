using System.Globalization;
using System.Text.Json;

internal sealed class RuntimeContextStatusService(
    TimeProvider? timeProvider = null,
    IExecRuntime? execRuntime = null)
{
    internal const int MaxSupportProbeCacheEntries = 256;
    private readonly object supportGate = new();
    private readonly Dictionary<ProviderIdentity, Lazy<Task<bool>>> support = [];
    private readonly LinkedList<ProviderIdentity> supportOrder = [];
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object budgetGate = new();
    private Task<ExecutionResourceBudget>? budgetSnapshot;
    private DateTimeOffset budgetExpiresAt;

    internal async Task<string> CreateAsync(
        ProviderConfig provider, string? reasoningEffort, int promptTokens, int contextMaximum,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<ExecutionResourceBudget> snapshot;
        lock (budgetGate)
        {
            if (budgetSnapshot is null || timeProvider.GetUtcNow() >= budgetExpiresAt)
            {
                budgetSnapshot = ReadBudgetAsync();
                budgetExpiresAt = timeProvider.GetUtcNow().AddSeconds(30);
            }
            snapshot = budgetSnapshot;
        }
        // Cancellation of one run does not cancel a shared, independently bounded read.
        var budget = await snapshot.WaitAsync(cancellationToken);
        return Create(provider, reasoningEffort, promptTokens, contextMaximum, budget);
    }

    private async Task<ExecutionResourceBudget> ReadBudgetAsync()
    {
        if (execRuntime is null) return ExecutionResourceBudget.Unknown;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1), timeProvider);
        try
        {
            return await execRuntime.GetResourceBudgetAsync(deadline.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
            or UnauthorizedAccessException or JsonException or InvalidOperationException
            || exception is OperationCanceledException && deadline.IsCancellationRequested)
        {
            // Optional diagnostic failure is explicitly unknown, never a fabricated budget.
            // Cache failures too so an unavailable sidecar does not delay every conversation.
            return ExecutionResourceBudget.Unknown;
        }
    }

    internal async Task<bool> IsSupportedAsync(
        ProviderConfig provider,
        IProviderRuntimeSystemMessageCapability capability,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(capability);
        var identity = ProviderIdentity.From(provider);
        Lazy<Task<bool>> probe;
        lock (supportGate)
        {
            if (!support.TryGetValue(identity, out probe!))
            {
                probe = new(
                    () => capability.ProbeRuntimeSystemMessageAsync(
                        provider, CancellationToken.None),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                support.Add(identity, probe);
                supportOrder.AddLast(identity);
                if (support.Count > MaxSupportProbeCacheEntries)
                {
                    var oldest = supportOrder.First!.Value;
                    supportOrder.RemoveFirst();
                    support.Remove(oldest);
                }
            }
        }
        try
        {
            return await probe.Value.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelling one run must not cancel or evict the shared identity probe.
            throw;
        }
        catch (ProviderContextUnavailableException)
        {
            // This hint is optional. A transient probe failure must not prevent an otherwise
            // admissible chat request, and the uncached identity will be retried later.
            Remove(identity, probe);
            return false;
        }
        catch
        {
            Remove(identity, probe);
            throw;
        }
    }

    private void Remove(ProviderIdentity key, Lazy<Task<bool>> value)
    {
        lock (supportGate)
        {
            if (!support.TryGetValue(key, out var current)
                || !ReferenceEquals(current, value)) return;
            support.Remove(key);
            supportOrder.Remove(key);
        }
    }

    internal string Create(
        ProviderConfig provider,
        string? reasoningEffort,
        int promptTokens,
        int contextMaximum,
        ExecutionResourceBudget? executionBudget = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentOutOfRangeException.ThrowIfNegative(promptTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var percentage = 100d * promptTokens / contextMaximum;
        var budget = executionBudget ?? ExecutionResourceBudget.Unknown;
        var thinking = reasoningEffort is null
            ? "provider-default"
            : JsonSerializer.Serialize(reasoningEffort);
        var status =
            "[Harness context status]\n" +
            $"Runtime: provider={JsonSerializer.Serialize(provider.Name)} " +
            $"(type={JsonSerializer.Serialize(provider.Type)}); " +
            $"model={JsonSerializer.Serialize(provider.Model)}; thinking={thinking}.\n" +
            $"Snapshot time: {timeProvider.GetUtcNow().ToString(
                "yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture)}.\n" +
            $"Exec cgroup: {budget.Cpu} / {budget.Memory} / {budget.Pids} " +
            "(visible shared limits, not free).\n" +
            (budget.Runtime is null ? "" : $"Exec runtime started: {budget.Runtime.StartedAt:O}; earlier live jobs/sessions do not survive restart.\n") +
            $"Prompt snapshot (excluding this notice): {promptTokens.ToString("N0", CultureInfo.InvariantCulture)} / " +
            $"{contextMaximum.ToString("N0", CultureInfo.InvariantCulture)} tokens " +
            $"({percentage.ToString("0.0", CultureInfo.InvariantCulture)}%).\n";
        return status +
            "This snapshot is not refreshed during tool exchanges and excludes later output. " +
            "Harness considers automatic maintenance at completed tool-group or turn boundaries, not at a token countdown; " +
            "the current task, pending work and recent suffix stay protected. Continue normal work. " +
            "Use context_status when newer last-request usage, thresholds or summary boundaries would help; " +
            "context_compact requests a safe checkpoint when useful, not on a schedule.\n" +
            "[/Harness context status]";
    }

    internal static bool TryProject(
        IReadOnlyList<HarnessMessage> messages,
        string status,
        bool useSystemRole,
        out List<HarnessMessage> projected)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        return TransientPromptEnvelope.TryProject(
            messages, [status], useSystemRole, out projected);
    }

    private readonly record struct ProviderIdentity(
        Guid Id,
        string Type,
        string BaseUrl,
        string Model,
        string ConfigurationJson)
    {
        internal static ProviderIdentity From(ProviderConfig provider) => new(
            provider.Id,
            provider.Type,
            provider.BaseUrl?.AbsoluteUri ?? string.Empty,
            provider.Model,
            provider.ConfigurationJson);
    }
}
