using System.Diagnostics;
using System.Text.Json;

// Lifetime: one admitted evidence batch. No worker, user-message persistence or
// independent retries. The final submit_goal_delta remains the sole goal writer.
internal sealed class GoalSummarySession(
    GoalLedgerStore store, GoalProgressSummarizer summarizer,
    bool enableThinking = false, int? thinkingTokenBudget = null,
    RuntimeSettings? runtimeSnapshot = null)
{
    private readonly Dictionary<string, (GoalSummaryResult Result, ProviderConfig? Provider)> cache = new(StringComparer.Ordinal);
    internal int RequestsUsed { get; private set; }
    internal int Remaining => GoalProgressSummary.MaximumRequests - RequestsUsed;
    internal HarnessTextCompletionOptions OptionsFor(PersistentGoalState? state) => new(
        EnableThinking: enableThinking,
        ThinkingTokenBudget: thinkingTokenBudget,
        Function: PersistentGoalLedgerContract.SubmissionFunction,
        AdditionalFunction: Remaining > 0 && GoalProgressSummary.HasEligibleProgress(state) ? GoalProgressSummary.Function : null);

    internal async Task<GoalSummaryReply> ExecuteAsync(GoalLedgerObservationSource source,
        Guid owner, Guid conversation, string arguments, TimeSpan availableTime, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Remaining <= 0) throw new InvalidOperationException("Goal summary request allowance exhausted.");
        var index = RequestsUsed++;
        var elapsed = Stopwatch.StartNew();
        // Optional preparation/resolution must not consume the time reserved for
        // the observer's final decision. Audit writes retain the parent token:
        // an uncertain persistence result is not an ordinary helper timeout.
        using var preparationDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (availableTime > TimeSpan.Zero) preparationDeadline.CancelAfter(availableTime);
        else preparationDeadline.Cancel();
        IReadOnlyList<string> refs = [];
        ProviderConfig? provider = null;
        HarnessTextUsage? summaryUsage = null;
        GoalSummaryResult result;
        var started = false;
        var cached = false;
        var selectionResolved = false;
        var preparing = false;
        string? key = null;
        try
        {
            refs = GoalProgressSummary.Parse(arguments);
            key = source.AttemptId.ToString("D") + ":" + string.Join(',', refs);
            if (cache.TryGetValue(key, out var previous))
            {
                result = previous.Result;
                provider = previous.Provider;
                cached = true;
            }
            else
            {
                preparing = true;
                preparationDeadline.Token.ThrowIfCancellationRequested();
                var prepared = await store.PrepareSummaryAsync(source, owner, conversation, refs, preparationDeadline.Token);
                source = prepared.Source;
                // Complete prompt admission before dispatch; no hidden whole-history
                // or recursive summary calls are introduced to fit a large selection.
                _ = GoalProgressSummary.CreatePrompt(prepared.Selection);
                selectionResolved = true;
                provider = await summarizer.ResolveAsync(owner, preparationDeadline.Token);
                preparing = false;
                if (provider is null)
                    result = GoalSummaryResult.Unavailable("unavailable", refs,
                        "No eligible compaction provider is configured. Keep the selected details; ordinary supported goal updates can still be submitted.");
                else
                {
                    await store.RecordSummaryAsync(source, owner, conversation, index,
                        Audit("running", null), append: true, provider.Id, token);
                    started = true;
                    var generated = await summarizer.CompleteAsync(provider, prepared.Selection,
                        availableTime - elapsed.Elapsed, token, runtimeSnapshot,
                        ProviderCallAttribution.For(owner, ProviderCallPurpose.GoalSummary));
                    result = generated.Result;
                    summaryUsage = generated.Usage;
                }
            }
        }
        catch (GoalSummaryRequestException exception)
        {
            result = GoalSummaryResult.Unavailable("invalid_request", refs, exception.Message);
        }
        catch (GoalLedgerUnavailableException exception) when (exception.ContextRequestRejected)
        {
            result = GoalSummaryResult.Unavailable("unavailable", refs,
                "The requested source group exceeds available scoped context. Select fewer current progress details or keep the originals.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (preparing && preparationDeadline.IsCancellationRequested)
        {
            result = GoalSummaryResult.Unavailable("unavailable", refs,
                "Optional summary preparation exceeded its time allowance. Keep the original details and submit an independently supported final decision.");
        }
        catch (Exception exception) when (exception is ProviderUnavailableException or ProviderProtocolException
            or UnsupportedProviderCapabilityException)
        {
            result = GoalSummaryResult.Unavailable("unavailable", refs,
                "The compaction provider is unavailable. No summary was applied; preserve the selected progress.");
        }
        // Cancellation and database/proof failures propagate. A success, unavailable
        // provider or invalid request changes neither goals nor observation progress.
        // A missing view/source is not a resolved row set. need_context can make
        // it available later in this very observation, so never cache that error.
        if (key is not null && selectionResolved && !cached) cache[key] = (result, provider);
        var returned = GoalProgressSummary.SerializeResult(result, Remaining, cached);
        await store.RecordSummaryAsync(source, owner, conversation, index,
            Audit("completed", returned), append: !started, runningProviderId: null, token);
        return new(source, returned);

        string Audit(string state, string? content) => JsonSerializer.Serialize(new
        {
            state,
            tool = GoalProgressSummary.Name,
            request = new { detailRefs = refs },
            providerId = provider?.Id,
            provider = provider is null ? null : new
            { provider.Name, provider.Type, provider.Model, requestTimeoutSeconds = (int)provider.RequestTimeout.TotalSeconds },
            cached,
            // Cached reuse has no second summarizer bill. Goal-model usage stays
            // on the parent observation's existing usage columns.
            usage = cached ? null : summaryUsage,
            result = content is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(content)
        }, GoalProgressSummary.Json);
    }
}

internal sealed record GoalSummaryReply(GoalLedgerObservationSource Source, string Content);
