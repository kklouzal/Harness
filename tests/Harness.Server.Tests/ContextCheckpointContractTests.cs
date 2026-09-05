using Xunit;

namespace Harness.Server.Tests;

public sealed class ContextCheckpointContractTests
{
    private static HarnessTurnResult Checkpoint() => new(
        "thread", "turn", "", "", [], new(null, null, null),
        HarnessFinishReason.Completed, [], ContextCheckpoint: true);

    [Fact]
    public void SettledInlineCheckpointHasNoObsoleteOutput()
    {
        RunWorker.ValidateProviderTurnResult(Checkpoint(), "Test", false, true, true);
    }

    [Fact]
    public void DeferredProviderCannotReturnAnInlineCheckpoint()
    {
        Assert.Throws<ProviderProtocolException>(() => RunWorker.ValidateProviderTurnResult(
            Checkpoint() with { ContinuationId = null, NativeTurnId = null, OrderedOutput = null },
            "Test", true, false, false));
    }

    [Fact]
    public void CheckpointCannotCarryUnsettledCallsOrObsoleteProse()
    {
        foreach (var invalid in new[]
        {
            Checkpoint() with { AssistantContent = "obsolete answer" },
            Checkpoint() with { ReasoningContent = "obsolete reasoning" },
            Checkpoint() with { ToolCalls = [new("call", "exec", "{}")] },
            Checkpoint() with { FinishReason = HarnessFinishReason.OutputLimit }
        })
            Assert.Throws<ProviderProtocolException>(() =>
                RunWorker.ValidateProviderTurnResult(invalid, "Test", false, true, true));
    }
}
