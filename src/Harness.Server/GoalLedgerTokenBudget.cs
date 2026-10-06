using System.Text;
using System.Globalization;

internal sealed record GoalLedgerBudget(int MaximumTokens, int? CurrentTokens, string Status, string Unit = "tokens")
{
    internal int SpilloverTokens => checked(MaximumTokens + (MaximumTokens + 3) / 4);
    internal string Instruction => CurrentTokens is int current
        ? FormattableString.Invariant($"Goal ledger budget ({Unit}; rendered guidance carrier): current={current}; maximum={MaximumTokens}; spillover ceiling={SpilloverTokens}; used={100d * current / MaximumTokens:F1}%; free={100d * (MaximumTokens - current) / MaximumTokens:F1}%. Negative free means over target: prioritize consolidation. This measures the prior projection; Core counts proposed changes before saving.")
        : $"Goal ledger budget ({Unit}): maximum={MaximumTokens.ToString(CultureInfo.InvariantCulture)}; spillover ceiling={SpilloverTokens.ToString(CultureInfo.InvariantCulture)}; current, used% and free% unavailable ({Status}). Do not guess counts; keep the ledger concise.";
}

// Owned by one observation. Reuse unchanged measurements across evidence expansion;
// retain no process-wide cache, transcript, or provider configuration.
internal sealed class GoalLedgerTokenBudget(
    ProviderConfig? provider, IProviderPromptMetricsCapability? metrics, int maximum,
    ILogger logger, bool nativeBytePolicy = false, bool systemRole = false,
    HarnessPromptMeasurementOptions? measurementOptions = null)
{
    internal const int MaximumInstructionBytes = 512;
    private string? previousProjection;
    private string? previousUser;
    private int? baseline;
    private GoalLedgerBudget? previousBudget;
    private bool measurementFailed;
    private readonly HarnessPromptMeasurementOptions options = measurementOptions ?? new();

    internal async Task ValidateAsync(GoalLedger ledger, string user, CancellationToken token)
    {
        var budget = await MeasureAsync(GoalGuidance.Snapshot(ledger), user, token);
        if (budget.CurrentTokens is not int current)
            throw new GoalLedgerUnavailableException("The main provider could not measure the proposed goal ledger; pending evidence was preserved.");
        if (current > budget.SpilloverTokens)
            throw new GoalLedgerUnavailableException(
                $"Proposed goal ledger uses {current} {budget.Unit}: target {maximum}, spillover ceiling {budget.SpilloverTokens}. " +
                "Consolidate superseded progress by revising a supported summary and retracting its replaced entries; preserve essential obligations and unresolved evidence.")
            { ProposalRejected = true };
    }

    internal async Task<GoalLedgerBudget> MeasureAsync(string projection, string user, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (projection == previousProjection && user == previousUser && previousBudget is not null)
            return previousBudget;
        if (user != previousUser) baseline = null;
        previousProjection = projection;
        previousUser = user;
        // The envelope omits blank sections. Its additive cost is exactly zero,
        // even when no tokenizer is available or an earlier measurement failed.
        if (string.IsNullOrWhiteSpace(projection))
            return previousBudget = new(maximum, 0, "empty", nativeBytePolicy && metrics is null ? "utf8_bytes" : "tokens");
        if (provider is { Enabled: true } && metrics is null && nativeBytePolicy)
            return previousBudget = new(maximum, Encoding.UTF8.GetByteCount(projection),
                "native exact count unavailable; conservative UTF-8 byte ceiling", "utf8_bytes");
        if (measurementFailed)
            return previousBudget = new(maximum, null, "main provider token measurement failed");
        if (provider is null || !provider.Enabled || metrics is null)
            return previousBudget = new(maximum, null, "main provider token counting unavailable");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(10, provider.RequestTimeout.TotalSeconds)));
        try
        {
            // Use the main conversation mode, not the hidden-completion/provider default.
            // Empty tools keep this projection-only measurement independent of tool-schema size.
            baseline ??= ProviderResultContract.ValidatePromptTokenCount(
                await metrics.CountPromptTokensAsync(provider, [HarnessMessage.User(user)], HarnessToolChoice.Auto, [], options, deadline.Token));
            var projected = new[] { HarnessMessage.GoalGuidance(projection, systemRole), HarnessMessage.User(user) };
            if (HarnessTranscript.MeasureUtf8(projected) > HarnessProviderLimits.MaxAggregateContextContentBytes)
                throw new ProviderContextUnavailableException("Goal ledger measurement exceeds the transcript bound.");
            var counted = ProviderResultContract.ValidatePromptTokenCount(
                await metrics.CountPromptTokensAsync(provider, projected, HarnessToolChoice.Auto, [], options, deadline.Token));
            if (counted < baseline.Value)
                throw new ProviderProtocolException("Goal ledger injection token delta was negative.");
            return previousBudget = new(maximum, counted - baseline.Value, "measured");
        }
        catch (Exception exception) when (
            exception is ProviderUnavailableException or ProviderProtocolException or UnsupportedProviderCapabilityException
                or HttpRequestException or IOException or TimeoutException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            // Preserve unknown explicitly. Admission and candidate validation decide
            // whether work can proceed; never fabricate a fitting count or retry here.
            measurementFailed = true;
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Goal ledger token measurement unavailable for provider {ProviderId}: {FailureType}",
                    provider.Id, exception.GetType().Name);
            return previousBudget = new(maximum, null, "main provider token measurement failed");
        }
    }
}
