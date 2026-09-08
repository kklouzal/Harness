using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillContractTests
{
    internal static SkillDocument Example => new("Validate a zebra archive", "Check zebra archive members safely.",
        "Before extracting a zebra archive.", ["An existing archive."], ["List members before extracting."],
        ["Do not trust archive paths."], ["Check every output is beneath the destination."], []);

    [Fact]
    public void CanonicalRenderingIsStableAndContainsEveryOrderedStep()
    {
        var document = Example with { Procedure = ["First operation.", "Second operation."] };
        var body = SkillContract.Render(document);
        Assert.Contains("- First operation.\n- Second operation.", body.Replace("\r\n", "\n"));
        Assert.Equal(SkillContract.HashContent(body), SkillContract.HashContent(SkillContract.Render(document)));
        Assert.True(Encoding.UTF8.GetByteCount(body) <= SkillContract.MaximumBodyBytes);
    }

    [Fact]
    public void EmptyRequiredSectionsInvalidUnicodeAndOversizeBodiesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => SkillContract.Render(Example with { Procedure = [] }));
        Assert.Throws<ArgumentException>(() => SkillContract.Render(Example with { Verify = [] }));
        Assert.Throws<ArgumentException>(() => SkillContract.Render(Example with { Title = "broken\ud800" }));
        Assert.Throws<ArgumentException>(() => SkillContract.Render(Example with { Procedure = Enumerable.Repeat(new string('界', 2000), 2).ToArray() }));
    }

    [Fact]
    public void QueryLimitCountsUnicodeScalarsWithoutSplittingSurrogates()
    {
        var query = string.Concat(Enumerable.Repeat("😀", 1024));
        Assert.Equal(query, SkillContract.NormalizeQuery(" " + query + " "));
        Assert.Throws<ArgumentException>(() => SkillContract.NormalizeQuery(query + "x"));
        Assert.Throws<ArgumentException>(() => SkillContract.NormalizeQuery(" "));
        Assert.Throws<ArgumentException>(() => SkillContract.NormalizeQuery("x\0y"));
    }
}
