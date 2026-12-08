internal sealed class GoalProgressSummarizer(
    IProviderRegistryReader providerRegistry, ProviderAdapterCatalog adapters,
    IRuntimeSettingsAccessor? runtimeSettings = null)
{
    internal static readonly HarnessTextCompletionOptions Options = new(EnableThinking: false);

    internal async Task<ProviderConfig?> ResolveAsync(Guid owner, CancellationToken token)
    {
        var provider = await providerRegistry.GetDefaultCompactionAsync(owner, token);
        return provider is not null && provider.VisibleTo(owner) && provider.Enabled
            && adapters.TryResolveCapability<IProviderPromptMetricsCapability>(provider.Type, out _)
            && adapters.TryResolveCapability<IProviderTextCompletionCapability>(provider.Type, out _)
            ? provider : null;
    }

    // A purpose-specific request on the existing compaction provider. Do not use
    // conversation-summary truncation, fragment trees, or generation retries here.
    internal async Task<GoalSummaryGeneration> CompleteAsync(ProviderConfig provider,
        GoalSummarySelection selection, TimeSpan availableTime, CancellationToken token,
        RuntimeSettings? runtimeSnapshot = null, ProviderCallAttribution? attribution = null)
    {
        token.ThrowIfCancellationRequested();
        HarnessTextUsage? usage = null;
        if (availableTime <= TimeSpan.Zero)
            return Unavailable("The observation has no time remaining for optional summarization.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(availableTime < provider.RequestTimeout ? availableTime : provider.RequestTimeout);
        try
        {
            // The goal observer supplies the snapshot that admitted its parent
            // request. Standalone callers resolve one snapshot here. This keeps a
            // helper continuation coherent and avoids another settings round trip.
            var runtime = runtimeSnapshot ?? (runtimeSettings is null
                ? null
                : await runtimeSettings.GetAsync(deadline.Token));
            var enableThinking = runtime?.CompactionEnableThinking == true;
            var messages = GoalProgressSummary.CreatePrompt(selection);
            var metrics = adapters.ResolveCapability<IProviderPromptMetricsCapability>(provider.Type);
            var completion = adapters.ResolveCapability<IProviderTextCompletionCapability>(provider.Type);
            var metadata = ProviderResultContract.Validate(await metrics.GetOrchestrationMetadataAsync(provider, deadline.Token));
            if (metadata.Capability.ContextMaximum is not int maximum)
                return Unavailable("Compaction-provider context capacity is unavailable; selected details were preserved.");
            var options = enableThinking
                ? Options with
                {
                    EnableThinking = true,
                    ThinkingTokenBudget = ReasoningBudgetPolicy.For(
                        HarnessReasoningWorkload.GoalLedger, maximum)
                }
                : Options;
            var promptTokens = ProviderResultContract.ValidatePromptTokenCount(
                await metrics.CountPlainPromptTokensAsync(provider, messages, options, deadline.Token));
            var completionAllowance = ReasoningBudgetPolicy.CompletionAllowance(
                GoalProgressSummary.CompletionTokens, options.ThinkingTokenBudget);
            if ((long)promptTokens + completionAllowance > maximum)
                return Unavailable("Selected details and required context do not fit the summarizer. Choose a smaller group; nothing was changed.");
            var response = await completion.CompleteNonStreamingAsync(provider, messages,
                completionAllowance, 0, GoalProgressSummary.MaximumProviderResponseBytes,
                runtime is null
                    ? HarnessPromptCaching.NoReuse
                    : RuntimePromptCaching.For(runtime, HarnessBackgroundPromptWorkload.Compaction),
                options with { Attribution = attribution }, deadline.Token);
            // Rejected content can still carry a valid provider usage receipt.
            // Capture only internally consistent counts before envelope validation
            // so discarded output does not silently erase an observed model bill.
            usage = KnownUsage(response?.Usage);
            response = ProviderResultContract.ValidateTextCompletion(response, GoalProgressSummary.MaximumProviderResponseBytes);
            if (response.FinishReason != HarnessFinishReason.Completed || response.FunctionCall is not null)
                return Unavailable("The summarizer did not return complete plain text. No partial result was used; selected details remain unchanged.");
            if (usage is null || usage.PromptTokens != promptTokens
                || usage.CompletionTokens > completionAllowance)
                return Unavailable("The summarizer returned inconsistent or unavailable usage metadata; selected details remain unchanged.");
            return new(GoalProgressSummary.Success(selection, response.Content), usage);
        }
        catch (GoalSummaryRequestException exception)
        {
            return Unavailable(exception.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is ProviderUnavailableException or ProviderProtocolException
            or HttpRequestException or IOException or TimeoutException or OperationCanceledException or UnsupportedProviderCapabilityException)
        {
            var rejectedUsage = exception switch
            {
                ProviderTextCompletionException rejected => rejected.Usage,
                ProviderFunctionSubmissionException rejected => rejected.Usage,
                _ => null
            };
            if (KnownUsage(rejectedUsage) is { } known) usage = known;
            // Never echo generated text or transport error bodies into the observer
            // as an operational instruction. A failed optimization changes no goals.
            return Unavailable("The compaction provider could not produce a usable summary within this observation. Preserve the original details or make an independently supported concise update.");
        }

        GoalSummaryGeneration Unavailable(string note) => new(
            GoalSummaryResult.Unavailable("unavailable", selection.Details.Select(GoalProgressSummary.DetailRef).ToArray(), note), usage);
    }

    private static HarnessTextUsage? KnownUsage(HarnessTextUsage? value) =>
        value is { PromptTokens: >= 0, CompletionTokens: >= 0 } known
            && (long)known.PromptTokens + known.CompletionTokens == known.TotalTokens
            ? known : null;
}

internal sealed record GoalSummaryGeneration(GoalSummaryResult Result, HarnessTextUsage? Usage);
