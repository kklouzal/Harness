internal enum HarnessReasoningWorkload
{
    GoalLedger,
    Compaction
}

internal static class ReasoningBudgetPolicy
{
    private const int CompactionPercent = 8;
    private const int GoalLedgerPercent = 4;
    private const int MinimumCompactionTokens = 2_048;
    private const int MaximumCompactionTokens = 12_288;
    private const int MinimumGoalLedgerTokens = 1_024;
    private const int MaximumGoalLedgerTokens = 8_192;

    internal static int For(HarnessReasoningWorkload workload, int contextMaximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextMaximum);
        var percent = workload == HarnessReasoningWorkload.Compaction
            ? CompactionPercent
            : GoalLedgerPercent;
        var minimum = workload == HarnessReasoningWorkload.Compaction
            ? MinimumCompactionTokens
            : MinimumGoalLedgerTokens;
        var maximum = workload == HarnessReasoningWorkload.Compaction
            ? MaximumCompactionTokens
            : MaximumGoalLedgerTokens;
        return Math.Clamp((int)Math.Min(int.MaxValue, (long)contextMaximum * percent / 100), minimum, maximum);
    }

    internal static int CompletionAllowance(int finalOutputTokens, int? thinkingTokenBudget) =>
        checked(finalOutputTokens + Math.Max(0, thinkingTokenBudget ?? 0));
}
