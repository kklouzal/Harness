/// <summary>
/// A dry run of active memory for one message (the agent editor's "Try a message"): the same query, retrieval, gate and
/// summary as a live user message, with the agent's current settings and thresholds and the text conversation's time
/// budget. Nothing is recorded, no conversation is excluded and the repetition guards (which depend on a conversation's
/// recent turns) do not apply. It returns what the owner's own memory would contribute and why, or why nothing.
/// </summary>
internal sealed partial class ActiveMemoryService
{
    internal const int MaximumPreviewMessageLength = 4_000;

    /// <summary>One retrieved passage as the gate saw it. Score is the reranker's when reranked, else the cosine.</summary>
    internal sealed record PreviewCandidate(string Source, bool Wiki, double? Score, bool SharesWord, bool Passed);

    internal sealed record Preview(string Outcome, string? Note, string Mode, bool Reranked, string? Reason, string? Stage,
        double? TopScore, double? Background, double? Margin, ActiveMemoryGateThresholds? Thresholds,
        IReadOnlyList<PreviewCandidate> Candidates, int Milliseconds);

    internal async Task<Preview> PreviewAsync(Guid owner, Guid agent, string message, bool summarize, bool pastConversations,
        CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        try
        {
            return await PreviewCoreAsync(owner, agent, message, summarize, pastConversations, started, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // As live (DeliverAsync): whatever fails, the message gets no note and the decision is "unavailable".
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Active memory preview failed for agent {AgentId} ({ExceptionType}); reported as unavailable",
                    agent, exception.GetType().Name);
            return new(ActiveMemoryOutcomes.Unavailable, null, summarize ? "summarize" : "strict", false, null, "error", null, null, null, null, [],
                (int)Math.Min(int.MaxValue, clock.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private async Task<Preview> PreviewCoreAsync(Guid owner, Guid agent, string message, bool summarize, bool pastConversations,
        long started, CancellationToken cancellationToken)
    {
        var mode = summarize ? "summarize" : "strict";
        Preview Without(string outcome, string? stage = null) => new(outcome, null, mode, false, null, stage, null, null, null, null, [],
            (int)clock.GetElapsedTime(started).TotalMilliseconds);
        var query = ActiveMemoryText.Query(message);
        if (ActiveMemoryText.IsTrivial(query)) return Without(ActiveMemoryOutcomes.Trivial);
        var embeddingProvider = await providerRegistry.GetDefaultEmbeddingAsync(owner, cancellationToken);
        if (embeddingProvider is not { Enabled: true }) return Without(ActiveMemoryOutcomes.Unavailable, "embedding");
        var reranker = await ResolveRerankerAsync(owner, cancellationToken);
        var withoutReranker = await ReadThresholdsAsync(owner, agent, ActiveMemoryProfile.Key(embeddingProvider, null), cancellationToken);
        var thresholds = reranker is null ? null
            : await ReadThresholdsAsync(owner, agent, ActiveMemoryProfile.Key(embeddingProvider, reranker.Value.Provider), cancellationToken);
        if (thresholds is null) reranker = null;
        thresholds ??= withoutReranker;
        if (thresholds is null) return Without(ActiveMemoryOutcomes.Uncalibrated);
        var deadline = new Deadline(clock, started, TextBudget);
        var retrieval = await RetrieveAsync(owner, agent, null, query, pastConversations, reranker, deadline, cancellationToken);
        if (retrieval.UnavailableStage is { } unavailable) return Without(ActiveMemoryOutcomes.Unavailable, unavailable);
        if (retrieval.Candidates.Count == 0) return Without(ActiveMemoryOutcomes.NoCandidates);
        if (reranker is not null && !retrieval.Reranked)
        {
            if (withoutReranker is null) return Without(ActiveMemoryOutcomes.Unavailable, "rerank");
            thresholds = withoutReranker;
        }
        var used = summarize ? thresholds.Summarize : thresholds.Strict;
        var gate = ActiveMemoryGate.Evaluate(retrieval.Candidates, retrieval.Background, retrieval.Reranked, used, summarize);
        double? Score(ActiveMemoryCandidate candidate) => retrieval.Reranked ? candidate.Rerank : candidate.Cosine;
        var candidates = retrieval.Candidates.OrderByDescending(candidate => Score(candidate) ?? double.MinValue)
            .ThenByDescending(candidate => candidate.Fused).Take(RerankDepth * 2)
            .Select(candidate => new PreviewCandidate(PreviewSource(candidate), candidate.Wiki,
                Score(candidate) is { } score && double.IsFinite(score) ? Math.Round(score, 4) : null, candidate.LexicalMatch,
                gate.Selected.Any(selected => selected.Key == candidate.Key))).ToArray();
        Preview With(string outcome, string? note, string? stage = null) => new(outcome, note, mode, retrieval.Reranked, gate.Reason, stage,
            Math.Round(gate.TopScore, 4), Math.Round(gate.Background, 4), Math.Round(gate.Margin, 4), used, candidates,
            (int)clock.GetElapsedTime(started).TotalMilliseconds);
        if (!gate.Passed) return With(ActiveMemoryOutcomes.Gated, null);
        if (!summarize) return With(ActiveMemoryOutcomes.Injected, PassageNote(gate.Selected[0]));
        var summary = await SummarizeAsync(owner, query, gate.Selected, deadline, cancellationToken);
        if (summary.Outcome == SummaryOutcome.Note) return With(ActiveMemoryOutcomes.Injected, summary.Note);
        if (summary.Outcome == SummaryOutcome.None) return With(ActiveMemoryOutcomes.ModelNone, null);
        // As live: the single best passage, only if it passes the strict gate.
        var strict = ActiveMemoryGate.Evaluate(retrieval.Candidates, retrieval.Background, retrieval.Reranked, thresholds.Strict, summarize: false);
        var label = summary.Outcome == SummaryOutcome.Rejected ? "summary_rejected" : "summary_unavailable";
        return strict.Passed
            ? With(ActiveMemoryOutcomes.Injected, PassageNote(strict.Selected[0]), label)
            : With(summary.Outcome == SummaryOutcome.Rejected ? ActiveMemoryOutcomes.Rejected : ActiveMemoryOutcomes.Unavailable, null, label);
    }

    // Where a passage comes from, as the note would name it.
    private static string PreviewSource(ActiveMemoryCandidate candidate) => candidate.Wiki
        ? (candidate.Header.StartsWith("Page: ", StringComparison.Ordinal) ? candidate.Header[6..] : candidate.Header)
        : $"Conversation \"{candidate.Title}\" on {candidate.Timestamp.ToUniversalTime():yyyy-MM-dd}";
}
