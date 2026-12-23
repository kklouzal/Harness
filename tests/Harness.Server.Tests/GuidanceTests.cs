using Xunit;

namespace Harness.Server.Tests;

public sealed class GuidanceTests
{
    [Fact]
    public void UserPrefixCarrierIsOnlyAProviderProjection()
    {
        var original = HarnessMessage.User("Keep the original request and media.").WithSource(Guid.NewGuid());
        var guidance = HarnessMessage.Guidance("CURRENT_NOTICE");
        var prefixed = Assert.Single(GuidanceMessages.ForProvider([guidance, original]));
        Assert.Equal("CURRENT_NOTICE\n\nKeep the original request and media.", prefixed.Content);
        Assert.Equal(original.SourceMessageId, prefixed.SourceMessageId);
        Assert.Equal("CURRENT_NOTICE", Assert.Single(GuidanceMessages.ForProvider([guidance])).Content);
        Assert.Equal("Keep the original request and media.", original.Content);
        Assert.Equal(HarnessMessageKind.Guidance, guidance.Kind);
    }

    [Fact]
    public void SystemRoleGuidanceExtendsOnlyTheLeadingInstruction()
    {
        var user = HarnessMessage.User("task");
        var leading = GuidanceMessages.ForProvider([HarnessMessage.Instruction("policy"), HarnessMessage.Guidance("notice", systemRole: true), user]);
        Assert.Equal(2, leading.Count);
        Assert.Equal((HarnessMessageKind.Instruction, "policy\n\nnotice"), (leading[0].Kind, leading[0].Content));
        Assert.Same(user, leading[1]);
        var later = GuidanceMessages.ForProvider([HarnessMessage.Instruction("policy"), user, HarnessMessage.Guidance("notice", systemRole: true)]);
        Assert.Equal(3, later.Count);
        Assert.True(later[^1].SystemRole);
        Assert.Equal("notice", later[^1].Content);
    }

    [Fact]
    public void GuidanceCannotSplitAToolCallFromItsResult()
    {
        var user = HarnessMessage.User("task");
        var call = HarnessMessage.Assistant(null, [new("call", "exec", "{}")]);
        var result = HarnessMessage.ToolResult("call", "result");
        var guidance = HarnessMessage.Guidance("CURRENT_NOTICE");
        HarnessTranscript.Validate([user, call, result, guidance]);
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate([user, call, guidance, result]));
    }

    [Fact]
    public void ManagedGuidanceNeverEntersConversationSummaryButUserQuotationsRemain()
    {
        var source = new RecentConversationSummarySource([
            HarnessMessage.User("User literally wrote [Harness runtime notice]."),
            HarnessMessage.Guidance("PRIVATE_FULL", true),
            HarnessMessage.Assistant(null, [new("call", "exec", "{}")]), HarnessMessage.ToolResult("call", "ACTUAL_EVIDENCE"),
            HarnessMessage.Guidance("PRIVATE_DELTA")]);
        var result = string.Join("\n", ProviderCompactionService.BuildRecentConversationMessages(source, 8192).Select(m => m.Content));
        Assert.DoesNotContain("PRIVATE_FULL", result);
        Assert.DoesNotContain("PRIVATE_DELTA", result);
        Assert.Contains("User literally wrote", result);
        Assert.Contains("ACTUAL_EVIDENCE", result);
    }

    [Fact]
    public void NativeStartUsesOneUserInputAndRebuildDoesNotExecuteHistoricalEffects()
    {
        var user = HarnessMessage.User("real input");
        var resumed = CodexMessageTranslator.Translate([HarnessMessage.Guidance("current state"), user], true);
        Assert.Equal("current state\n\nreal input", resumed.UserText);
        Assert.Empty(resumed.HistoryItems);
        var checkpoint = CodexMessageTranslator.Translate([HarnessMessage.Instruction("policy"), user,
            HarnessMessage.Assistant(null, [new("done", "exec", "{}")]), HarnessMessage.ToolResult("done", "completed effect"),
            HarnessMessage.Guidance("latest state")], false, contextCheckpointResume: true);
        Assert.Equal(CodexMessageTranslator.ContextCheckpointResumeInput, checkpoint.UserText);
        Assert.Contains(checkpoint.HistoryItems, item => item.GetRawText().Contains("completed effect", StringComparison.Ordinal));
        Assert.Equal("real input", user.Content);
    }

    [Fact]
    public void NativeSafetyAdmissionNeverInventsMissingOccupancyOrForgetsRetainedAdditions()
    {
        var reported = new ContextRequestMeasurement(1, DateTimeOffset.UtcNow, 100, 200,
            "tokens", null, false, IsProviderReported: true);
        Assert.False(GuidanceMessages.FitsNativeInput(null, 0, "new state", 16));
        Assert.False(GuidanceMessages.FitsNativeInput(reported with { IsProviderReported = false }, 0, "new state", 16));
        Assert.True(GuidanceMessages.FitsNativeInput(reported, 10, "new state", 16));
        Assert.False(GuidanceMessages.FitsNativeInput(reported, 80, "new state", 16));
        Assert.False(GuidanceMessages.FitsNativeInput(reported with { PromptUsage = long.MaxValue - 1, MaximumUsage = long.MaxValue }, 0, "new state", 16));
        Assert.True(GuidanceMessages.FitsNativeInput(reported with { MaximumUsage = long.MaxValue }, 262144, "new state", 4096));
        Assert.False(GuidanceMessages.FitsNativeInput(reported with { PromptUsage = -1 }, 0, "state", 0));
        Assert.False(GuidanceMessages.FitsNativeInput(reported, -1, "state", 0));
        Assert.False(GuidanceMessages.FitsNativeInput(reported, 0, "state", -1));
    }
}
