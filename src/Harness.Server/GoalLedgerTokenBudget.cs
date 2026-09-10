using System.Globalization;

internal sealed record GoalLedgerBudget(int MaximumTokens, int? CurrentTokens, string Status)
{
    internal string Instruction => CurrentTokens is int current
        ? FormattableString.Invariant($"Goal ledger token budget (main provider, rendered user-message injection delta): current={current}; maximum={MaximumTokens}; used={100d * current / MaximumTokens:F1}%; free={100d * (MaximumTokens - current) / MaximumTokens:F1}%. Negative free means over budget. This measures the supplied prior projection, not your proposed changes.")
        : $"Goal ledger token budget: maximum={MaximumTokens.ToString(CultureInfo.InvariantCulture)}; current, used% and free% unavailable ({Status}). Do not guess token counts; keep the ledger concise.";
}

// Owned by one observation. Reuse unchanged measurements across evidence expansion;
// retain no process-wide cache, transcript, or provider configuration.
internal sealed class GoalLedgerTokenBudget(
    ProviderConfig? provider, IProviderPromptMetricsCapability? metrics, int maximum,
    ILogger logger)
{
    internal const int MaximumInstructionBytes = 512;
    private string? previousProjection;
    private string? previousUser;
    private int? baseline;
    private GoalLedgerBudget? previousBudget;
    private bool measurementFailed;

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
            return previousBudget = new(maximum, 0, "empty");
        if (measurementFailed)
            return previousBudget = new(maximum, null, "main provider token measurement failed");
        if (provider is null || !provider.Enabled || metrics is null)
            return previousBudget = new(maximum, null, "main provider token counting unavailable");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(10, provider.RequestTimeout.TotalSeconds)));
        try
        {
            baseline ??= ProviderResultContract.ValidatePromptTokenCount(
                await metrics.CountPlainPromptTokensAsync(provider, [HarnessMessage.User(user)], deadline.Token));
            if (!TransientPromptEnvelope.TryProject([HarnessMessage.User(user)], [projection], false, out var projected))
                throw new ProviderContextUnavailableException("Goal ledger measurement exceeds the transcript bound.");
            var counted = ProviderResultContract.ValidatePromptTokenCount(
                await metrics.CountPlainPromptTokensAsync(provider, projected, deadline.Token));
            if (counted < baseline.Value)
                throw new ProviderProtocolException("Goal ledger injection token delta was negative.");
            return previousBudget = new(maximum, counted - baseline.Value, "measured");
        }
        catch (Exception exception) when (
            exception is ProviderUnavailableException or ProviderProtocolException or UnsupportedProviderCapabilityException
                or HttpRequestException or IOException or TimeoutException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            // Advisory telemetry must not turn an otherwise valid goal update into
            // a failure. Report the missing measurement without fabricated numbers.
            measurementFailed = true;
            logger.LogWarning("Goal ledger token measurement unavailable for provider {ProviderId}: {FailureType}",
                provider.Id, exception.GetType().Name);
            return previousBudget = new(maximum, null, "main provider token measurement failed");
        }
    }
}
