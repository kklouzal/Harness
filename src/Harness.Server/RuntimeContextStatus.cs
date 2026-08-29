using System.Collections.Concurrent;
using System.Globalization;

internal sealed class RuntimeContextStatusService(CompactionPolicySettings compactionSettings)
{
    private readonly ConcurrentDictionary<ProviderIdentity, bool> support = new();
    private readonly ConcurrentDictionary<ProviderIdentity, Lazy<Task<bool>>> probes = new();

    internal async Task<bool> IsSupportedAsync(
        ProviderConfig provider,
        IProviderRuntimeSystemMessageCapability capability,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(capability);
        var identity = ProviderIdentity.From(provider);
        if (support.TryGetValue(identity, out var cached)) return cached;

        var probe = probes.GetOrAdd(identity, _ => new Lazy<Task<bool>>(
            () => capability.ProbeRuntimeSystemMessageAsync(provider, CancellationToken.None),
            LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            var result = await probe.Value.WaitAsync(cancellationToken);
            support.TryAdd(identity, result);
            return result;
        }
        catch (ProviderContextUnavailableException)
        {
            // This hint is optional. A transient probe failure must not prevent an otherwise
            // admissible chat request, and the uncached identity will be retried later.
            return false;
        }
        finally
        {
            if (probe.IsValueCreated && probe.Value.IsCompleted)
            {
                if (probes.TryGetValue(identity, out var current)
                    && ReferenceEquals(current, probe))
                    probes.TryRemove(identity, out _);
            }
        }
    }

    internal string Create(int promptTokens, int contextMaximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(promptTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var threshold = ConversationCompactionPlanner.TriggerTokens(
            contextMaximum, compactionSettings.TriggerPercentage);
        var percentage = 100d * promptTokens / contextMaximum;
        var status =
            "[Harness context status]\n" +
            "Snapshot at the start of this turn; figures exclude this status message.\n" +
            $"Current prompt context: {promptTokens.ToString("N0", CultureInfo.InvariantCulture)} / " +
            $"{contextMaximum.ToString("N0", CultureInfo.InvariantCulture)} tokens " +
            $"({percentage.ToString("0.0", CultureInfo.InvariantCulture)}%).\n";
        status += promptTokens < threshold
            ? $"Automatic compaction becomes eligible at " +
              $"{threshold.ToString("N0", CultureInfo.InvariantCulture)} tokens " +
              $"({compactionSettings.TriggerPercentage}%); " +
              $"{(threshold - promptTokens).ToString("N0", CultureInfo.InvariantCulture)} tokens remain until that threshold.\n"
            : "The automatic-compaction threshold has been reached. Harness may compact an " +
              "eligible older prefix at a run boundary.\n";
        return status + "[/Harness context status]";
    }

    internal static bool TryProject(
        IReadOnlyList<HarnessMessage> messages,
        string status,
        out List<HarnessMessage> projected)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        projected = messages
            .Where(message => message.Kind != HarnessMessageKind.RuntimeInstruction)
            .ToList();
        var userIndex = projected.FindLastIndex(message => message.Kind == HarnessMessageKind.User);
        if (userIndex < 0)
            throw new InvalidOperationException(
                "Runtime context status requires an active Harness user message.");
        projected.Insert(userIndex, HarnessMessage.RuntimeInstruction(status));

        var aggregateBytes = 0;
        foreach (var message in projected)
        {
            if (message.Content is not null)
            {
                if (!HarnessTranscript.TryAddContextContentBytes(
                        ref aggregateBytes, message.Content))
                    return false;
            }
        }
        HarnessTranscript.Validate(projected);
        return true;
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
