internal enum HarnessReasoningWorkload
{
    GoalLedger,
    Compaction,
    // Dream reviews and the curator's semantic review.
    MemoryMaintenance,
    // The curator's proposals on TensorFold.
    MemoryCuration
}

internal static class ReasoningBudgetPolicy
{
    private const int CompactionPercent = 8;
    private const int GoalLedgerPercent = 4;
    private const int MinimumCompactionTokens = 2_048;
    private const int MaximumCompactionTokens = 12_288;
    private const int MinimumGoalLedgerTokens = 1_024;
    private const int MaximumGoalLedgerTokens = 8_192;
    // A safety cap, not a target. gemma4 drafts its answer early and then re-verifies it until any cap: at 16,384, 12 of
    // 13 Dream stage-1 replays (review/feature-audit-20261111/dream-tuning-r15.md) and 251 of 307 production semantic
    // reviews (review/feature-audit-20261111/curator-r19.md) ran to the cap. 8,192 kept Dream's quality, and no replayed
    // review verdict got worse than at 16,384, in about half the time; 6,144 lost Dream quality.
    private const int MemoryMaintenancePercent = 8;
    private const int MinimumMemoryMaintenanceTokens = 2_048;
    private const int MaximumMemoryMaintenanceTokens = 8_192;
    // Curator proposals ran to any cap like the reviews, but replays (curator-r19.md) returned valid decisions on 10 of
    // 10 at 4,096 and 8 of 10 at 8,192 (a stray loadPageIds of paths, a suppression in an additions-only batch).
    private const int MaximumMemoryCurationTokens = 4_096;

    internal static int For(HarnessReasoningWorkload workload, int contextMaximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var (percent, minimum, maximum) = workload switch
        {
            HarnessReasoningWorkload.Compaction =>
                (CompactionPercent, MinimumCompactionTokens, MaximumCompactionTokens),
            HarnessReasoningWorkload.MemoryMaintenance =>
                (MemoryMaintenancePercent, MinimumMemoryMaintenanceTokens, MaximumMemoryMaintenanceTokens),
            HarnessReasoningWorkload.MemoryCuration =>
                (MemoryMaintenancePercent, MinimumMemoryMaintenanceTokens, MaximumMemoryCurationTokens),
            _ => (GoalLedgerPercent, MinimumGoalLedgerTokens, MaximumGoalLedgerTokens)
        };
        return Math.Clamp((int)Math.Min(int.MaxValue, (long)contextMaximum * percent / 100), minimum, maximum);
    }

    internal static int CompletionAllowance(int finalOutputTokens, int? thinkingTokenBudget) =>
        checked(finalOutputTokens + Math.Max(0, thinkingTokenBudget ?? 0));
}
