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
