internal enum HarnessReasoningWorkload
{
    GoalLedger,
    Compaction,
    MemoryMaintenance,
    Dream
}

internal static class ReasoningBudgetPolicy
{
    private const int CompactionPercent = 8;
    private const int GoalLedgerPercent = 4;
    private const int MinimumCompactionTokens = 2_048;
    private const int MaximumCompactionTokens = 12_288;
    private const int MinimumGoalLedgerTokens = 1_024;
    private const int MaximumGoalLedgerTokens = 8_192;
    // A safety cap, not a target: measured Dream reasoning ended by itself at
    // 3.2k-5.8k tokens on 5-501-message chunks (review/dreaming-20261030).
    private const int MemoryMaintenancePercent = 8;
    private const int MinimumMemoryMaintenanceTokens = 2_048;
    private const int MaximumMemoryMaintenanceTokens = 16_384;
    // Dream's reviews draft their answer early and then re-verify it until the cap; a 16,384-token cap
    // ran 12 of 13 stage-1 replays to the cap with the same answers it gave at a lower cap
    // (review/feature-audit-20261111/dream-tuning-r15.md).
    private const int MaximumDreamTokens = 8_192;

    internal static int For(HarnessReasoningWorkload workload, int contextMaximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var (percent, minimum, maximum) = workload switch
        {
            HarnessReasoningWorkload.Compaction =>
                (CompactionPercent, MinimumCompactionTokens, MaximumCompactionTokens),
            HarnessReasoningWorkload.MemoryMaintenance =>
                (MemoryMaintenancePercent, MinimumMemoryMaintenanceTokens, MaximumMemoryMaintenanceTokens),
            HarnessReasoningWorkload.Dream =>
                (MemoryMaintenancePercent, MinimumMemoryMaintenanceTokens, MaximumDreamTokens),
            _ => (GoalLedgerPercent, MinimumGoalLedgerTokens, MaximumGoalLedgerTokens)
        };
        return Math.Clamp((int)Math.Min(int.MaxValue, (long)contextMaximum * percent / 100), minimum, maximum);
    }

    internal static int CompletionAllowance(int finalOutputTokens, int? thinkingTokenBudget) =>
        checked(finalOutputTokens + Math.Max(0, thinkingTokenBudget ?? 0));
}
