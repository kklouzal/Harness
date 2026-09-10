using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TextBoundsTests
{
    [Theory]
    [InlineData("abc", 0, "")]
    [InlineData("abc", 2, "ab")]
    [InlineData("abc", 3, "abc")]
    [InlineData("abc", 9, "abc")]
    [InlineData("😀end", 1, "")]
    [InlineData("😀end", 2, "😀")]
    [InlineData("x😀end", 2, "x")]
    [InlineData("x😀end", 3, "x😀")]
    public void CharacterBoundsPreserveValidUnicode(string input, int maximum, string expected)
    {
        var result = TextBounds.Truncate(input, maximum);
        Assert.Equal(expected, result);
        Assert.True(result.Length <= maximum);
        _ = new UTF8Encoding(false, true).GetBytes(result);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", true)]
    [InlineData("line\nnext\tcolumn", true)]
    [InlineData("café 中文 😀", true)]
    [InlineData("\0", false)]
    [InlineData("before\0after", false)]
    [InlineData("\ud83d\ude00", true)]
    public void PersistableTextRejectsOnlyUnrepresentableContent(string? value, bool expected) =>
        Assert.Equal(expected, TextBounds.IsPersistable(value));

    [Theory]
    [InlineData("native\0id")]
    public void ChannelIdentifiersRejectUnpersistableText(string value) =>
        Assert.Throws<ChannelManagementValidationException>(() =>
            ChannelManagementValidation.ValidateNativeIdentifier(value, "ID"));

    [Fact]
    public void UnpairedSurrogatesAreRejectedWithoutAttributeEncoding()
    {
        // Construct malformed UTF-16 at runtime: attribute strings themselves
        // are encoded in metadata and must not repair the input under test.
        foreach (var value in new[] { new string((char)0xd800, 1), new string((char)0xdc00, 1), new string((char)0xd800, 1) + "x" })
        {
            Assert.False(TextBounds.IsPersistable(value));
            Assert.Throws<ChannelManagementValidationException>(() =>
                ChannelManagementValidation.ValidateNativeIdentifier(value, "ID"));
        }
    }

    [Fact]
    public void DiagnosticCopiesRepairInvalidTextWithoutChangingTheSourceOrSizeContract()
    {
        var source = "tool\0" + new string((char)0xd800, 1) + " 😀 end";
        for (var limit = 0; limit <= source.Length; limit++)
        {
            var result = TextBounds.BoundDiagnostic(source, limit);
            Assert.True(TextBounds.IsPersistable(result));
            Assert.True(result.Length <= limit);
        }
        Assert.Contains('\0', source);
        Assert.Equal("tool\uFFFD\uFFFD 😀 end", TextBounds.BoundDiagnostic(source, source.Length));
        Assert.Equal("unchanged 😀", TextBounds.BoundDiagnostic("unchanged 😀", 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => TextBounds.BoundDiagnostic(source, -1));
    }

    [Fact]
    public void NegativeBoundsAreRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TextBounds.Truncate("text", -1));

    [Fact]
    public void DerivedChannelTitlesPreserveUnicodeAtEveryCutBoundary()
    {
        var id = Guid.NewGuid();
        var encoding = new UTF8Encoding(false, true);
        for (var prefix = 0; prefix < ChannelManagementValidation.MaxBindingDisplayNameLength; prefix++)
        {
            var displayName = new string('x', prefix) + "😀" + new string('y', 100);
            var titles = new[] {
                ChannelConversationControl.ConversationTitle(displayName, id),
                ChannelConversationControl.SubconversationTitle(displayName, "1234567😀native", id)
            };
            foreach (var title in titles)
            {
                Assert.True(title.Length <= ChannelManagementValidation.MaxBindingDisplayNameLength);
                _ = encoding.GetBytes(title);
                Assert.EndsWith(id.ToString("N")[..8], title, StringComparison.Ordinal);
            }
        }
    }
}
