using System.Globalization;
using System.Text.Json;

internal sealed class RuntimeContextStatusService(
    TimeProvider? timeProvider = null,
    IOwnerRuntimes? ownerRuntimes = null,
    string? timeZoneId = null)
{
    // The instance's time zone (InstanceTimeZone: the one commands run in and Dreaming's days follow), for the snapshot's local date and time.
    private readonly InstanceTimeZone.Value timeZone = timeZoneId is null ? InstanceTimeZone.Current : InstanceTimeZone.Named(timeZoneId);
    internal const int MaxSupportProbeCacheEntries = 256;
    private readonly object supportGate = new();
    private readonly Dictionary<ProviderIdentity, Lazy<Task<bool>>> support = [];
    private readonly LinkedList<ProviderIdentity> supportOrder = [];
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object budgetGate = new();
    // By owner: each figure is one Pod's cgroup and start time, and must not reach another owner's or a later Pod's status.
    private readonly Dictionary<Guid, (IExecRuntime Runtime, Task<ExecutionResourceBudget> Snapshot, DateTimeOffset ExpiresAt)> budgets = [];
    private const int MaximumCachedBudgets = 256;

    internal async Task<string> CreateAsync(
        Guid ownerUserId, int promptTokens, int contextMaximum,
        CancellationToken cancellationToken, IReadOnlyList<HarnessToolDefinition>? tools = null, bool multiUserChannel = false,
        bool estimated = false, DateOnly? promptDay = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Passive: reports what a running Pod says, and starting one for a status line would defeat idle stop.
        var runtime = ownerRuntimes?.TryRunning(ownerUserId);
        if (runtime is null) return Create(promptTokens, contextMaximum, ExecutionResourceBudget.Unknown, tools, multiUserChannel, estimated, promptDay);
        Task<ExecutionResourceBudget> snapshot;
        lock (budgetGate)
        {
            var now = timeProvider.GetUtcNow();
            if (!budgets.TryGetValue(ownerUserId, out var cached) || now >= cached.ExpiresAt || !ReferenceEquals(runtime, cached.Runtime))
            {
                if (budgets.Count >= MaximumCachedBudgets)
                    foreach (var expired in budgets.Where(entry => now >= entry.Value.ExpiresAt).Select(entry => entry.Key).ToArray())
                        budgets.Remove(expired);
                if (budgets.Count >= MaximumCachedBudgets) budgets.Clear();
                budgets[ownerUserId] = cached = (runtime, ReadBudgetAsync(runtime), now.AddSeconds(30));
            }
            snapshot = cached.Snapshot;
        }
        // Cancellation of one run does not cancel a shared, independently bounded read.
        var budget = await snapshot.WaitAsync(cancellationToken);
        return Create(promptTokens, contextMaximum, budget, tools, multiUserChannel, estimated, promptDay);
    }

    private async Task<ExecutionResourceBudget> ReadBudgetAsync(IExecRuntime execRuntime)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1), timeProvider);
        try
        {
            return await execRuntime.GetResourceBudgetAsync(deadline.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
            or UnauthorizedAccessException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            // Cancelled is this read's deadline, or its connection closing with an environment that is stopping: never a run's.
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
        int promptTokens,
        int contextMaximum,
        ExecutionResourceBudget? executionBudget = null,
        IReadOnlyList<HarnessToolDefinition>? tools = null,
        bool multiUserChannel = false,
        // promptTokens comes from the last count and the text added since, not from a count of this prompt.
        bool estimated = false,
        // The date the provider's template writes at the start of the prompt, where it writes one.
        DateOnly? promptDay = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(promptTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var percentage = 100d * promptTokens / contextMaximum;
        var budget = executionBudget ?? ExecutionResourceBudget.Unknown;
        var now = timeProvider.GetUtcNow();
        var today = InstanceTimeZone.Day(now.UtcDateTime, timeZone);
        // Persisted with its run's input and replayed unchanged, so it states facts as of the run's start. The provider,
        // model and effort are not repeated here: they do not change what the model should do.
        return "[Harness context status]\n" +
            $"Snapshot: {LocalSnapshot(now, timeZone)}\n" +
            (promptDay is null || promptDay == today ? ""
                : $"Today is {today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}; the date at the start of the prompt is the day this context began.\n") +
            // No running Pod, or one whose limits could not be read: three unknowns tell the model nothing.
            (budget is { Cpu: "unknown", Memory: "unknown", Pids: "unknown" } ? ""
                : $"Exec cgroup: {budget.Cpu} / {budget.Memory} / {budget.Pids} (visible shared limits, not free).\n") +
            (budget.Runtime is null ? "" : $"Exec runtime started: {budget.Runtime.StartedAt:O}; earlier live jobs/sessions do not survive restart.\n") +
            $"Context utilization: {(estimated ? "about " : "")}{promptTokens.ToString("N0", CultureInfo.InvariantCulture)} / " +
            $"{contextMaximum.ToString("N0", CultureInfo.InvariantCulture)} tokens " +
            $"({percentage.ToString("0.0", CultureInfo.InvariantCulture)}%)\n" +
            ToolUseNudge(tools, multiUserChannel) +
            "[/Harness context status]";
    }

    /// <summary>The status with an agent's team lines (SubagentStore.TeamStatusAsync) before its closing marker.</summary>
    internal static string WithTeam(string status, string lines)
    {
        const string Close = "[/Harness context status]";
        return status.EndsWith(Close, StringComparison.Ordinal) ? status[..^Close.Length] + lines + "\n" + Close
            : throw new InvalidOperationException("The runtime status has no closing marker.");
    }

    /// <summary>
    /// "date=2026-11-08 (Sunday) time=14:05 MST": the local date, weekday and 24-hour time in the zone, with the zone's
    /// abbreviation from its tzdata rule (daylight or standard as it applies at that instant), or its UTC offset.
    /// </summary>
    internal static string LocalSnapshot(DateTimeOffset utc, string timeZoneId) => LocalSnapshot(utc, InstanceTimeZone.Named(timeZoneId));

    internal static string LocalSnapshot(DateTimeOffset utc, InstanceTimeZone.Value timeZone)
    {
        var (local, abbreviation) = Local(utc, timeZone);
        return $"date={local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} " +
            $"({local.ToString("dddd", CultureInfo.InvariantCulture)}) " +
            $"time={local.ToString("HH:mm", CultureInfo.InvariantCulture)} {abbreviation}";
    }

    /// <summary>"2026-11-08 14:05 MST": the snapshot's local date, time and zone name, for a time people read.</summary>
    internal static string LocalDateTime(DateTimeOffset utc, InstanceTimeZone.Value timeZone)
    {
        var (local, abbreviation) = Local(utc, timeZone);
        return $"{local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} {abbreviation}";
    }

    // A zone without a name (InstanceTimeZone.Value.Id null) has no zone file to take an abbreviation from: its offset is shown.
    private static (DateTimeOffset Local, string Abbreviation) Local(DateTimeOffset utc, InstanceTimeZone.Value timeZone)
    {
        var local = TimeZoneInfo.ConvertTime(utc, timeZone.Zone);
        return (local, (timeZone.Id is { } id ? Abbreviation(id, timeZone.Zone.IsDaylightSavingTime(local)) : null)
            ?? "UTC" + local.ToString("zzz", CultureInfo.InvariantCulture));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Standard, string? Daylight)?> Abbreviations = new();

    // The POSIX TZ rule at the end of a TZif file (RFC 8536 section 3.3), e.g. "MST7" or "MST7MDT,M3.2.0,M11.1.0":
    // its names are the zone's own abbreviations. Numeric names ("<+0530>") are shown without their brackets.
    private static string? Abbreviation(string timeZoneId, bool daylight)
    {
        var names = Abbreviations.GetOrAdd(timeZoneId, static id =>
        {
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine("/usr/share/zoneinfo", id));
                var end = bytes.Length - 1;
                if (end < 1 || bytes[end] != (byte)'\n') return null;
                var start = Array.LastIndexOf(bytes, (byte)'\n', end - 1) + 1;
                var rule = System.Text.Encoding.ASCII.GetString(bytes, start, end - start);
                var match = System.Text.RegularExpressions.Regex.Match(rule,
                    @"^(<[^>]+>|[A-Za-z]{3,})[-+]?\d{1,2}(?::\d{2}){0,2}(<[^>]+>|[A-Za-z]{3,})?");
                if (!match.Success) return null;
                static string Clean(string name) => name.Trim('<', '>');
                return (Clean(match.Groups[1].Value), match.Groups[2].Success ? Clean(match.Groups[2].Value) : null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        });
        return names is not { } value ? null : daylight && value.Daylight is { } summer ? summer : value.Standard;
    }

    // Measured against a long, tool-free voice history with thinking off:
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

    // gemma4 writes options into its reply text instead of calling ask_user; this sentence in the turn's frame moved it
    // where no ask_user description did (tool tuning group 6).
    internal const string ChoiceRule = "When the user is to pick from options, call ask_user instead of listing them in text.";

    // A multi-user run's line ends with MultiUserChannel.FrameRule, the turn-level half of the prompt block's last rule; on
    // its own line when there are no tools.
    internal static string ToolUseNudge(IReadOnlyList<HarnessToolDefinition>? tools, bool multiUserChannel = false)
    {
        if (tools is null || tools.Count == 0) return multiUserChannel ? MultiUserChannel.FrameRule + "\n" : "";
        var areas = ToolAreas.Where(area => area.Tools.Any(name => tools.Any(tool => tool.Name == name)))
            .Select(area => area.Area).ToArray();
        return "Tools come first: if a tool can do or answer the next message" +
            (areas.Length == 0 ? "" : $" ({string.Join(", ", areas)})") +
            ", call it now, before any reply text, and answer from its result. " +
            "Never claim an action, lookup or result you did not get from a tool this turn." +
            (tools.Any(tool => tool.Name == AskUserTool.Name) ? " " + ChoiceRule : "") +
            (multiUserChannel ? " " + MultiUserChannel.FrameRule : "") + "\n";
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
