using Xunit;

public sealed class AttachmentLimitsTests
{
    [Fact]
    public void TurnAttachmentLimitsMatchThePublishedContract()
    {
        Assert.Equal(6, AttachmentLimits.MaxFilesPerTurn);
        Assert.Equal(25L * 1024 * 1024, AttachmentLimits.MaxFileBytes);
        Assert.Equal(150L * 1024 * 1024, AttachmentLimits.MaxTurnBytes);
        Assert.Equal(AttachmentLimits.MaxFileBytes + 64L * 1024,
            AttachmentLimits.MaxMultipartBytes);
    }
}
