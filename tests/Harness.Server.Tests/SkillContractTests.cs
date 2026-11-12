using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillContractTests
{
    internal static SkillDocument Example => new("Validate a zebra archive", "Check zebra archive members safely.",
        "Before extracting a zebra archive.", ["An existing archive."], ["List members before extracting.", "Extract only members whose resolved path stays beneath the destination."],
        ["Do not trust archive paths."], ["Check every output is beneath the destination."], []);

    // A review's checks object: every check with a reason and its verdict.
    internal static Dictionary<string, object> ReviewChecks(bool sourceFidelity = true, bool outcomeSupported = true, bool privacySafe = true,
        bool boundedApplicability = true, bool reusableClass = true, bool nonObviousMethod = true) => new()
        {
            ["sourceFidelity"] = new { reason = "Steps match e1.", passed = sourceFidelity },
            ["outcomeSupported"] = new { reason = "e1 shows the result.", passed = outcomeSupported },
            ["privacySafe"] = new { reason = "No private values.", passed = privacySafe },
            ["boundedApplicability"] = new { reason = "Scoped to archives.", passed = boundedApplicability },
            ["reusableClass"] = new { reason = "Any archive extraction.", passed = reusableClass },
            ["nonObviousMethod"] = new { reason = "Path escape check.", passed = nonObviousMethod }
        };

    // A distillation candidate item: the document plus the author's worthiness statement.
    internal static System.Text.Json.Nodes.JsonObject Candidate(SkillDocument document, string kind = "technique")
    {
        var item = System.Text.Json.JsonSerializer.SerializeToNode(document, SkillContract.Json)!.AsObject();
        item["kind"] = kind;
        item["nonObvious"] = new System.Text.Json.Nodes.JsonArray("Archive member paths can escape the destination through .. segments or links.");
        item["reusableBeyond"] = "Any archive extraction in another project.";
        return item;
    }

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
