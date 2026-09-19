using Xunit;

namespace Harness.Server.Tests;

public sealed class ReasoningBudgetPolicyTests
{
    [Fact]
    public void BoundedWorkloadsReserveReasoningAndFinalOutputTogether()
    {
        var budget = ReasoningBudgetPolicy.For(HarnessReasoningWorkload.Compaction, 131_072);
        Assert.Equal(10_485, budget);
        Assert.Equal(14_581, ReasoningBudgetPolicy.CompletionAllowance(4_096, budget));
    }

    [Fact]
    public void InteractiveUnlimitedSentinelDoesNotAddHiddenReserve()
    {
        Assert.Equal(4_096, ReasoningBudgetPolicy.CompletionAllowance(4_096, -1));
    }
}
