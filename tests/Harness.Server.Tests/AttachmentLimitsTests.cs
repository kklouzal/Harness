using Xunit;

public sealed class AttachmentLimitsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public void NonpersistableNamesAreRejectedBeforeFilesystemOrDatabaseUse(int invalidCodeUnit)
    {
        // Attribute strings are UTF-8 metadata and would replace an unpaired
        // surrogate before the test sees it. Construct the actual boundary value.
        var name = "invalid" + (char)invalidCodeUnit + "name.txt";
        Assert.False(AttachmentEndpoints.TryFileName(name, out _));
    }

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
