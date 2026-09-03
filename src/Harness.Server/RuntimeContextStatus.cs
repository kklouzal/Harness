using System.Globalization;
using System.Text.Json;

internal sealed class RuntimeContextStatusService(
    CompactionPolicySettings compactionSettings,
    TimeProvider? timeProvider = null)
{
    internal const int MaxSupportProbeCacheEntries = 256;
    private readonly object supportGate = new();
    private readonly Dictionary<ProviderIdentity, Lazy<Task<bool>>> support = [];
    private readonly LinkedList<ProviderIdentity> supportOrder = [];
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;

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
        int contextMaximum)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentOutOfRangeException.ThrowIfNegative(promptTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var threshold = ConversationCompactionPlanner.TriggerTokens(
            contextMaximum, compactionSettings.TriggerPercentage);
        var percentage = 100d * promptTokens / contextMaximum;
        var thinking = reasoningEffort is null
            ? "provider-default"
            : JsonSerializer.Serialize(reasoningEffort);
        var status =
            "[Harness context status]\n" +
            $"Runtime: provider={JsonSerializer.Serialize(provider.Name)} " +
            $"(type={JsonSerializer.Serialize(provider.Type)}); " +
            $"model={JsonSerializer.Serialize(provider.Model)}; thinking={thinking}.\n" +
            $"Turn started: {timeProvider.GetUtcNow().ToString(
                "yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture)}.\n" +
            $"Turn-start prompt (excluding this message): {promptTokens.ToString("N0", CultureInfo.InvariantCulture)} / " +
            $"{contextMaximum.ToString("N0", CultureInfo.InvariantCulture)} tokens " +
            $"({percentage.ToString("0.0", CultureInfo.InvariantCulture)}%).\n";
        status += promptTokens < threshold
            ? $"Compaction threshold: " +
              $"{threshold.ToString("N0", CultureInfo.InvariantCulture)} tokens " +
              $"({compactionSettings.TriggerPercentage}%); " +
              $"{(threshold - promptTokens).ToString("N0", CultureInfo.InvariantCulture)} remain.\n"
            : "Compaction threshold reached. Harness may compact an " +
              "eligible older prefix at a run boundary.\n";
        return status + "[/Harness context status]";
    }

    internal static bool TryProject(
        IReadOnlyList<HarnessMessage> messages,
        string status,
        bool useSystemRole,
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
        if (useSystemRole)
            projected.Insert(userIndex, HarnessMessage.RuntimeInstruction(status));
        else
            projected[userIndex] = HarnessMessage.User(
                status + "\n\n" + projected[userIndex].Content);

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
