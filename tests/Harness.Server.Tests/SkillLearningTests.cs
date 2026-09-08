using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningTests
{
    private static readonly Guid Source = Guid.Parse("12345678-1234-1234-1234-123456789abc");
    private static readonly SkillLearningEvidence[] Evidence = [new(Source.ToString("D"), "tool", "Verified output", false)];

    [Fact]
    public void DiscoveryNoCandidateIsSuccessfulAndUnresolvedWorkRemainsBounded()
    {
        var result = SkillLearningContract.Discovery("""
            {"routines":[],"unresolved":[{"operation":"Inspect archive","evidenceRefs":["12345678-1234-1234-1234-123456789abc"],"missingEvidence":"Await independent output readback"}],"capacityExceeded":false,"readRequests":[]}
            """, Evidence);
        Assert.Empty(result.Routines);
        Assert.Single(result.Unresolved);
    }

    [Fact]
    public void DiscoveryRejectsInventedEvidenceAndDuplicateFields()
    {
        var bad = JsonSerializer.Serialize(new
        {
            routines = new[] { new { operation = "Inspect archive", avoidedDiscovery = "Identify unsafe links", evidenceRefs = new[] { Guid.NewGuid().ToString("D") }, unknowns = "" } },
            unresolved = Array.Empty<SkillUnresolved>(),
            capacityExceeded = false,
            readRequests = Array.Empty<SkillLearningRead>()
        });
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Discovery(bad, Evidence));
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"routines\":[],\"unresolved\":[],\"capacityExceeded\":false}", Evidence));
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"unresolved\":[],\"capacityExceeded\":true}", Evidence));
    }

    [Fact]
    public void CandidateRequiresCompleteProcedureAndSuppliedEvidence()
    {
        var json = JsonSerializer.Serialize(new
        {
            candidate = SkillContractTests.Example,
            evidenceRefs = new[] { Source.ToString("D") },
            existingSkillId = (Guid?)null,
            expectedRevision = (int?)null,
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var parsed = SkillLearningWorker.ParseCandidate(json, Evidence);
        Assert.NotNull(parsed.Candidate);
        Assert.Equal(Source.ToString("D"), Assert.Single(parsed.Refs));
        Assert.Null(parsed.ExistingSkillId);
        Assert.Throws<ProviderProtocolException>(() => SkillLearningWorker.ParseCandidate(json, []));
        var incomplete = JsonSerializer.Serialize(new
        {
            candidate = SkillContractTests.Example with { Verify = [] },
            evidenceRefs = new[] { Source.ToString("D") },
            existingSkillId = (Guid?)null,
            expectedRevision = (int?)null,
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        Assert.Throws<ArgumentException>(() => SkillLearningWorker.ParseCandidate(incomplete, Evidence));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void IndependentReviewRequiresEveryCheckAndCurrentToken(bool privacy, bool expected)
    {
        var token = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new
        {
            workToken = token.ToString("D"),
            approved = true,
            sourceFidelity = true,
            outcomeSupported = true,
            privacySafe = privacy,
            boundedApplicability = true,
            evidenceRefs = new[] { Source.ToString("D") },
            issues = "",
            readRequests = Array.Empty<SkillLearningRead>()
        });
        Assert.Equal(expected, SkillLearningContract.Review(json, token, Evidence));
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Review(json, Guid.NewGuid(), Evidence));
    }

    [Fact]
    public void TypedInternalAppendIsExcludedWithoutRemovingUserSteeringOrBreakingUnicode()
    {
        const string content = "A😀BCinternalUSER";
        GoalLedgerInputSpan[] spans = [new(4, 12, "internal_wake"), new(12, 16, "user_steering")];
        Assert.Equal("A😀BCUSER", SkillLearningStore.ExcludeInternalAppends(content, spans));
    }

    [Fact]
    public void MalformedProviderUnicodeIsAProtocolFailure()
    {
        var value = SkillLearningContract.Parse("\"\\uD800\"");
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Text(value, 100));
        var invalidProperty = SkillLearningContract.Parse("{\"\\uD800\":true}");
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Shape(invalidProperty, "expected"));
    }

    [Fact]
    public void SourceReadsAreBoundedPersistedAndCannotInventAnOffset()
    {
        var state = new SkillLearningState([new("tool", Source, DateTime.UtcNow, "hash", 40000)], [], 0, null, [], []);
        string Read(int offset) => JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef = Source.ToString("D"), offset } } });
        var first = SkillLearningContract.Expand(Read(8192), state)!;
        Assert.Equal(1, first.ReadExpansions);
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(8192), first));
        var restored = JsonSerializer.Deserialize<SkillLearningState>(JsonSerializer.Serialize(first))!;
        var second = SkillLearningContract.Expand(Read(16384), restored)!;
        Assert.Equal(2, second.ReadExpansions);
        Assert.Throws<ProviderContextUnavailableException>(() => SkillLearningContract.Expand(Read(24576), second));
        Assert.Throws<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(40000), state));
    }

    [Fact]
    public void RoutineSettlementDoesNotDiscardOtherDiscoveredOperations()
    {
        SkillRoutine routine = new("Inspect", "Discovery", [Source.ToString("D")], "");
        var state = new SkillLearningState([], [routine, routine], 0, SkillContractTests.Example, [], [], Guid.NewGuid(), 1);
        var first = SkillLearningStore.NextRoutine(state);
        Assert.Equal("distill", first.Stage);
        Assert.Null(first.State.Candidate);
        Assert.Null(first.State.ExistingSkillId);
        Assert.Equal("done", SkillLearningStore.NextRoutine(first.State).Stage);
    }
}
