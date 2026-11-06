using System.Globalization;
using System.Text.Json;

internal sealed class RuntimeContextStatusService(
    TimeProvider? timeProvider = null,
    IOwnerRuntimes? ownerRuntimes = null)
{
    internal const int MaxSupportProbeCacheEntries = 256;
    private readonly object supportGate = new();
    private readonly Dictionary<ProviderIdentity, Lazy<Task<bool>>> support = [];
    private readonly LinkedList<ProviderIdentity> supportOrder = [];
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object budgetGate = new();
    // By owner: each figure is one Pod's cgroup, and must not reach another owner's status.
    private readonly Dictionary<Guid, (Task<ExecutionResourceBudget> Snapshot, DateTimeOffset ExpiresAt)> budgets = [];
    private const int MaximumCachedBudgets = 256;

    internal async Task<string> CreateAsync(
        Guid ownerUserId, ProviderConfig provider, string? reasoningEffort, int promptTokens, int contextMaximum,
        CancellationToken cancellationToken, IReadOnlyList<HarnessToolDefinition>? tools = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Passive: reports what a running Pod says, and starting one for a status line would defeat idle stop.
        var runtime = ownerRuntimes?.TryRunning(ownerUserId);
        if (runtime is null) return Create(provider, reasoningEffort, promptTokens, contextMaximum, ExecutionResourceBudget.Unknown, tools);
        Task<ExecutionResourceBudget> snapshot;
        lock (budgetGate)
        {
            var now = timeProvider.GetUtcNow();
            if (!budgets.TryGetValue(ownerUserId, out var cached) || now >= cached.ExpiresAt)
            {
                if (budgets.Count >= MaximumCachedBudgets)
                    foreach (var expired in budgets.Where(entry => now >= entry.Value.ExpiresAt).Select(entry => entry.Key).ToArray())
                        budgets.Remove(expired);
                if (budgets.Count >= MaximumCachedBudgets) budgets.Clear();
                budgets[ownerUserId] = cached = (ReadBudgetAsync(runtime), now.AddSeconds(30));
            }
            snapshot = cached.Snapshot;
        }
        // Cancellation of one run does not cancel a shared, independently bounded read.
        var budget = await snapshot.WaitAsync(cancellationToken);
        return Create(provider, reasoningEffort, promptTokens, contextMaximum, budget, tools);
    }

    private async Task<ExecutionResourceBudget> ReadBudgetAsync(IExecRuntime execRuntime)
    {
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
            // Cache failures too so an unavailable execution runtime does not delay every conversation.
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
        var probeTools = capability.RuntimeSystemMessageTools;
        var identity = ProviderIdentity.From(provider, probeTools);
        Lazy<Task<bool>> probe;
        lock (supportGate)
        {
            if (!support.TryGetValue(identity, out probe!))
            {
                probe = new(
                    () => capability.ProbeRuntimeSystemMessageAsync(
                        provider, probeTools, CancellationToken.None),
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
        ExecutionResourceBudget? executionBudget = null,
        IReadOnlyList<HarnessToolDefinition>? tools = null)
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
            // Persisted with its run's input: later runs replay it unchanged.
            "This snapshot is not refreshed during tool exchanges or later runs and excludes later output. " +
            "Harness considers automatic maintenance at completed tool-group or turn boundaries, not at a token countdown; " +
            "the current task, pending work and recent suffix stay protected. Continue normal work. " +
            "Use context_status for newer last-request usage, thresholds or summary boundaries; " +
            "context_compact requests a safe checkpoint when useful, not on a schedule.\n" +
            ToolUseNudge(tools) +
            "[/Harness context status]";
    }

    // Measured against a long, tool-free voice history with thinking off (review/tool-calling-20261030):
    // models there answer in character and describe tool results they never got. This line, at the
    // turn's input, is what made them call the tool; naming the tool areas the conversation actually
    // has mattered, and so did "the next message".
    private static readonly (string Area, string[] Tools)[] ToolAreas =
    [
        ("web lookups", ["web_search", "web_fetch"]),
        ("memory", ["memory_search", "memory_edit"]),
        ("schedules", ["cron_edit"]),
        ("files", ["file_read", "file_edit"]),
        ("streams", ["cloak_streams", "cloak_capture"]),
        ("music", ["cloak_music"]),
    ];

    internal static string ToolUseNudge(IReadOnlyList<HarnessToolDefinition>? tools)
    {
        if (tools is null || tools.Count == 0) return "";
        var areas = ToolAreas.Where(area => area.Tools.Any(name => tools.Any(tool => tool.Name == name)))
            .Select(area => area.Area).ToArray();
        return "Tools come first: if a tool can do or answer the next message" +
            (areas.Length == 0 ? "" : $" ({string.Join(", ", areas)})") +
            ", call it now, before any reply text, and answer from its result. " +
            "Never claim an action, lookup or result you did not get from a tool this turn.\n";
    }

    private readonly record struct ProviderIdentity(
        Guid Id,
        string Type,
        string BaseUrl,
        string Model,
        string ConfigurationJson,
        string ToolFingerprint)
    {
        internal static ProviderIdentity From(ProviderConfig provider, IReadOnlyList<HarnessToolDefinition> tools) => new(
            provider.Id,
            provider.Type,
            provider.BaseUrl?.AbsoluteUri ?? string.Empty,
            provider.Model,
            provider.ConfigurationJson,
            HarnessToolCatalog.ContinuationFingerprint(provider, "runtime-system-message", "", tools));
    }
}
