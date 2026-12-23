using Xunit;

namespace Harness.Server.Tests;

public sealed class CompactionPublicationGuardTests
{
    [Fact]
    public void FingerprintTracksCountedPromptControlAndEpochNotUnrenderedTime()
    {
        var reference = new SkillGuidanceReference(Guid.NewGuid(), 1, Guid.NewGuid(), CreatedAt: DateTimeOffset.UnixEpoch);
        HarnessMessage[] first = [HarnessMessage.User("real"), HarnessMessage.Guidance("notice", true), HarnessMessage.SkillGuidance("skill", reference)];
        HarnessMessage[] later = [first[0], first[1], HarnessMessage.SkillGuidance("skill",
            reference with { CreatedAt = DateTimeOffset.UnixEpoch.AddDays(1) })];
        var hash = CompactionPublicationGuard.PromptFingerprint(first, 1, "high");
        Assert.Equal(hash, CompactionPublicationGuard.PromptFingerprint(later, 1, "high"));
        Assert.NotEqual(hash, CompactionPublicationGuard.PromptFingerprint(first, 2, "high"));
        Assert.NotEqual(hash, CompactionPublicationGuard.PromptFingerprint(first, 1, "none"));
        Assert.NotEqual(hash, CompactionPublicationGuard.PromptFingerprint(
            [HarnessMessage.User("steered"), first[1], first[2]], 1, "high"));
        Assert.NotEqual(hash, CompactionPublicationGuard.PromptFingerprint(
            [first[0], HarnessMessage.Guidance("notice", false), first[2]], 1, "high"));
        Assert.NotEqual(hash, CompactionPublicationGuard.PromptFingerprint(
            [first[0], HarnessMessage.Guidance("updated notice", true), first[2]], 1, "high"));
        Assert.NotEqual(CompactionPublicationGuard.PromptFingerprint(
            [first[0], HarnessMessage.SkillGuidance("old skill body")], 1),
            CompactionPublicationGuard.PromptFingerprint(
                [first[0], HarnessMessage.SkillGuidance("updated skill body")], 1));
    }

    [Fact]
    public void SettingsFingerprintExcludesUnrelatedSchedulingAndPresentationRevision()
    {
        var settings = new RuntimeSettings(16, 900, 3600, 3, 4096, 8192, 1);
        var hash = CompactionPublicationGuard.SettingsFingerprint(settings);
        Assert.Equal(hash, CompactionPublicationGuard.SettingsFingerprint(
            settings with { Revision = 99, ForegroundExecTimeoutSeconds = 100 }));
        Assert.NotEqual(hash, CompactionPublicationGuard.SettingsFingerprint(settings with { ReservedCompletionTokens = 17 }));
        Assert.NotEqual(hash, CompactionPublicationGuard.SettingsFingerprint(settings with { RecentSummaryTargetCharacters = 1024 }));
        Assert.NotEqual(hash, CompactionPublicationGuard.SettingsFingerprint(settings with { CompactionEnableThinking = true }));
    }
}
