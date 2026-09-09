using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningTests
{
    private static readonly Guid Source = Guid.Parse("12345678-1234-1234-1234-123456789abc");
    private static readonly SkillLearningEvidence[] Evidence = [new(Source.ToString("D"), "tool", "Verified output", false)];

    [Fact]
    public void PrivateStageContractsRequireGroundedUnresolvedEvidenceAndBoundedReads()
    {
        var functions = new[] { SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction, SkillLearningContract.ReviewFunction };
        Assert.Equal(new[] { "submit_skill_discovery", "submit_skill_candidate", "submit_skill_review" }, functions.Select(f => f.Name));
        foreach (var function in functions)
        {
            Assert.False(string.IsNullOrWhiteSpace(function.Description));
            var parameters = function.Parameters;
            Assert.Equal("object", parameters.GetProperty("type").GetString());
            Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
            var reads = parameters.GetProperty("properties").GetProperty("readRequests");
            Assert.Equal(2, reads.GetProperty("maxItems").GetInt32());
            Assert.Equal(SkillLearningContract.MaxSourceCharacters, reads.GetProperty("items").GetProperty("properties").GetProperty("offset").GetProperty("minimum").GetInt32());
        }
        var unresolved = functions[0].Parameters.GetProperty("properties").GetProperty("unresolved");
        Assert.Equal(1, unresolved.GetProperty("items").GetProperty("properties").GetProperty("evidenceRefs").GetProperty("minItems").GetInt32());
        var invalid = """
            {"routines":[],"unresolved":[{"operation":"Inspect archive","evidenceRefs":[],"missingEvidence":"Await output"}],"capacityExceeded":false,"readRequests":[]}
            """;
        Assert.Equal("invalid_response:invalid_evidence", Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(invalid, Evidence)).Category);
    }

    [Theory]
    [InlineData("true", "capacity_exceeded", "capacity_exceeded")]
    [InlineData("\"secret-value\"", "invalid_response:invalid_schema", "expected_boolean")]
    public void CapacityDeclineIsDistinctFromMalformedFlag(string flag, string category, string reason)
    {
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"unresolved\":[],\"capacityExceeded\":" + flag + ",\"readRequests\":[]}", Evidence));
        Assert.Equal(category, failure.Category);
        Assert.Equal($"{category}; stage=discovery; path=$.capacityExceeded; reason={reason}", failure.Diagnostic("discovery"));
        Assert.DoesNotContain("secret-value", failure.Diagnostic("discovery"));
    }

    [Theory]
    [InlineData("{\"secret-field\":\"secret-value\"}", "unknown_field", "$")]
    [InlineData("{\"routines\":[{\"operation\":false,\"avoidedDiscovery\":\"x\",\"evidenceRefs\":[],\"unknowns\":\"\"}],\"unresolved\":[],\"capacityExceeded\":false,\"readRequests\":[]}", "invalid_string", "$.routines[0].operation")]
    [InlineData("{\"routines\":null,\"unresolved\":[],\"capacityExceeded\":true,\"readRequests\":[]}", "array_count_or_type", "$.routines")]
    public void DiagnosticsUseOnlySchemaPathsAndFixedReasons(string text, string reason, string path)
    {
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(text, Evidence));
        Assert.Equal("invalid_response:invalid_schema", failure.Category);
        Assert.Equal($"invalid_response:invalid_schema; stage=discovery; path={path}; reason={reason}", failure.Diagnostic("discovery"));
        Assert.DoesNotContain("secret", failure.Diagnostic("discovery"));
    }

    [Fact]
    public void CandidateParametersExposeCanonicalBoundsAndEvidenceLimit()
    {
        var properties = SkillLearningWorker.DistillationFunction.Parameters.GetProperty("properties");
        var document = properties.GetProperty("candidate").GetProperty("anyOf")[1].GetProperty("properties");
        foreach (var (name, maximum) in new[] { ("title", SkillContract.MaximumTitleCharacters), ("summary", SkillContract.MaximumSummaryCharacters), ("useWhen", SkillContract.MaximumUseWhenCharacters) })
        {
            Assert.False(document.GetProperty(name).TryGetProperty("minLength", out _));
            Assert.False(document.GetProperty(name).TryGetProperty("maxLength", out _));
            Assert.Contains($"Length: 1 to {maximum} Unicode characters.", document.GetProperty(name).GetProperty("description").GetString());
        }
        foreach (var name in new[] { "requires", "procedure", "avoid", "verify", "capabilityRequirements" })
        {
            var section = document.GetProperty(name);
            Assert.Equal(name is "procedure" or "verify" ? 1 : 0, section.GetProperty("minItems").GetInt32());
            Assert.Equal(SkillContract.MaximumSectionItems, section.GetProperty("maxItems").GetInt32());
            Assert.False(section.GetProperty("items").TryGetProperty("minLength", out _));
            Assert.False(section.GetProperty("items").TryGetProperty("maxLength", out _));
            Assert.Contains($"Length: 1 to {SkillContract.MaximumItemCharacters} Unicode characters.", section.GetProperty("items").GetProperty("description").GetString());
        }
        Assert.Equal(1, properties.GetProperty("expectedRevision").GetProperty("minimum").GetInt32());
        var refs = new[]
        {
            properties.GetProperty("evidenceRefs"),
            SkillLearningContract.ReviewFunction.Parameters.GetProperty("properties").GetProperty("evidenceRefs"),
            SkillLearningContract.DiscoveryFunction.Parameters.GetProperty("properties").GetProperty("routines").GetProperty("items").GetProperty("properties").GetProperty("evidenceRefs")
        };
        Assert.All(refs, item => Assert.Equal(SkillLearningContract.MaxEvidenceRefs, item.GetProperty("maxItems").GetInt32()));
        var sources = Enumerable.Range(0, SkillLearningContract.MaxEvidenceRefs + 1)
            .Select(_ => new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "Verified", false)).ToArray();
        var within = JsonSerializer.SerializeToElement(sources.Take(SkillLearningContract.MaxEvidenceRefs).Select(item => item.Ref));
        Assert.Equal(SkillLearningContract.MaxEvidenceRefs, SkillLearningContract.Refs(within, sources, true).Length);
        var overflow = JsonSerializer.SerializeToElement(sources.Select(item => item.Ref));
        Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Refs(overflow, sources, true));
    }

    [Theory]
    [InlineData("{", "invalid_response:invalid_json")]
    [InlineData("{\"routines\":[],\"routines\":[]}", "invalid_response:invalid_schema")]
    public void ParserDiagnosticsAreFixedCodesWithoutResponseContent(string content, string category)
    {
        var error = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(content, Evidence));
        Assert.Equal(category, error.Category);
    }

    [Theory]
    [InlineData((int)HarnessFinishReason.OutputLimit, "{\"routines\":[] ", "invalid_response:incomplete:output_limit")]
    [InlineData((int)HarnessFinishReason.ToolCalls, "secret", "invalid_response:incomplete:tool_calls")]
    [InlineData((int)HarnessFinishReason.Completed, "  ", "invalid_response:empty:completed")]
    public void CompletionDiagnosticsPreserveKnownFinishReason(int finish, string content, string category)
    {
        var error = Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ValidateCompletion(new(content, (HarnessFinishReason)finish, new(1, 2, 3))));
        Assert.Equal(category, error.Category);
        Assert.DoesNotContain("secret", error.Category);
    }

    [Fact]
    public void InventedEvidenceHasADistinctDiagnostic()
    {
        var refs = JsonSerializer.Deserialize<JsonElement>("[\"unknown\"]");
        Assert.Equal("invalid_response:invalid_evidence", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningContract.Refs(refs, Evidence, true)).Category);
    }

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
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Discovery(bad, Evidence));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"routines\":[],\"unresolved\":[],\"capacityExceeded\":false}", Evidence));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"unresolved\":[],\"capacityExceeded\":true}", Evidence));
    }

    [Fact]
    public void CandidatePreservesExecutableEscapesThroughParsingAndRendering()
    {
        const string procedure = "Parse with csv.DictReader(io.StringIO(text.removeprefix('\\ufeff'))).";
        var candidate = SkillContractTests.Example with { Procedure = [procedure] };
        var json = JsonSerializer.Serialize(new
        {
            candidate,
            evidenceRefs = new[] { Source.ToString("D") },
            existingSkillId = (Guid?)null,
            expectedRevision = (int?)null,
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var parsed = SkillLearningWorker.ParseCandidate(json, Evidence);
        Assert.Equal(procedure, Assert.Single(Assert.IsType<SkillDocument>(parsed.Candidate).Procedure));
        Assert.Contains(procedure, SkillContract.Render(parsed.Candidate!));
    }

    [Theory]
    [InlineData("title", SkillContract.MaximumTitleCharacters, false)]
    [InlineData("summary", SkillContract.MaximumSummaryCharacters, false)]
    [InlineData("useWhen", SkillContract.MaximumUseWhenCharacters, false)]
    [InlineData("requires", SkillContract.MaximumItemCharacters, true)]
    [InlineData("procedure", SkillContract.MaximumItemCharacters, true)]
    [InlineData("avoid", SkillContract.MaximumItemCharacters, true)]
    [InlineData("verify", SkillContract.MaximumItemCharacters, true)]
    [InlineData("capabilityRequirements", SkillContract.MaximumItemCharacters, true)]
    public void ReceiptStillEnforcesStringBoundsOmittedFromProviderGrammar(string field, int maximum, bool array)
    {
        foreach (var length in new[] { 0, maximum, maximum + 1 })
        {
            var candidate = JsonSerializer.SerializeToNode(SkillContractTests.Example, SkillContract.Json)!;
            var text = new string('x', length);
            candidate[field] = array ? JsonSerializer.SerializeToNode(new[] { text }) : JsonSerializer.SerializeToNode(text);
            var json = JsonSerializer.Serialize(new
            {
                candidate,
                evidenceRefs = new[] { Source.ToString("D") },
                existingSkillId = (Guid?)null,
                expectedRevision = (int?)null,
                readRequests = Array.Empty<SkillLearningRead>()
            }, SkillContract.Json);
            if (length == maximum) Assert.NotNull(SkillLearningWorker.ParseCandidate(json, Evidence).Candidate);
            else Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(json, Evidence));
        }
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
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningWorker.ParseCandidate(json, []));
        var incomplete = JsonSerializer.Serialize(new
        {
            candidate = SkillContractTests.Example with { Verify = [] },
            evidenceRefs = new[] { Source.ToString("D") },
            existingSkillId = (Guid?)null,
            expectedRevision = (int?)null,
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var invalid = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(incomplete, Evidence));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.candidate.verify; reason=invalid_procedure", invalid.Diagnostic("distill"));
    }

    [Theory]
    [InlineData("title", "false", "$.candidate.title")]
    [InlineData("procedure", "[{\"secret-field\":\"secret-value\"}]", "$.candidate.procedure[0]")]
    [InlineData("verify", "[null]", "$.candidate.verify[0]")]
    public void CandidateDiagnosticsPreserveOnlyValidatedSchemaPaths(string field, string value, string path)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
        {
            candidate = SkillContractTests.Example,
            evidenceRefs = new[] { Source.ToString("D") },
            existingSkillId = (Guid?)null,
            expectedRevision = (int?)null,
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json))!;
        payload["candidate"]![field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(payload.ToJsonString(), Evidence));
        Assert.Equal($"invalid_response:invalid_schema; stage=distill; path={path}; reason=invalid_procedure", failure.Diagnostic("distill"));
        Assert.DoesNotContain("secret", failure.Diagnostic("distill"));
    }

    [Theory]
    [InlineData(true, "", true)]
    [InlineData(false, "", false)]
    [InlineData(true, "Executable literal differs from the evidence.", false)]
    public void IndependentReviewRequiresEveryCheckNoIssuesAndCurrentToken(bool privacy, string issues, bool expected)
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
            issues = issues.Length == 0 ? Array.Empty<string>() : new[] { issues },
            readRequests = Array.Empty<SkillLearningRead>()
        });
        Assert.Equal(expected, SkillLearningContract.Review(json, token, Evidence));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Review(json, Guid.NewGuid(), Evidence));
    }

    [Fact]
    public void ReviewIssuesRequireBoundedNonemptyStrings()
    {
        var token = Guid.NewGuid();
        string Response(object issues) => JsonSerializer.Serialize(new
        {
            workToken = token.ToString("D"),
            approved = true,
            sourceFidelity = true,
            outcomeSupported = true,
            privacySafe = true,
            boundedApplicability = true,
            evidenceRefs = new[] { Source.ToString("D") },
            issues,
            readRequests = Array.Empty<SkillLearningRead>()
        });
        foreach (var invalid in new object[] { "", new[] { "" }, new[] { " " }, new string?[] { null },
            Enumerable.Repeat("Defect", SkillLearningContract.MaxReviewIssues + 1).ToArray(),
            new[] { new string('x', SkillLearningContract.MaxReviewIssueCharacters + 1) } })
            Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(Response(invalid), token, Evidence));
        var maximum = Enumerable.Repeat(new string('x', SkillLearningContract.MaxReviewIssueCharacters), SkillLearningContract.MaxReviewIssues).ToArray();
        Assert.False(SkillLearningContract.Review(Response(maximum), token, Evidence));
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
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Text(value, 100));
        var invalidProperty = SkillLearningContract.Parse("{\"\\uD800\":true}");
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Shape(invalidProperty, "expected"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    public void SourceExpansionRejectsNonObjectResponsesAsHeldProtocolFailures(string content)
    {
        var state = new SkillLearningState([], [], 0, null, [], []);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(content, state));
        Assert.Equal("invalid_response:invalid_schema", failure.Category);
    }

    [Fact]
    public void SourceReadsAreBoundedPersistedAndCannotInventAnOffset()
    {
        var state = new SkillLearningState([new("tool", Source, DateTime.UtcNow, "hash", 40000)], [], 0, null, [], []);
        string Read(int offset) => JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef = Source.ToString("D"), offset } } });
        var first = SkillLearningContract.Expand(Read(8192), state)!;
        Assert.Equal(1, first.ReadExpansions);
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(8192), first));
        var restored = JsonSerializer.Deserialize<SkillLearningState>(JsonSerializer.Serialize(first))!;
        var second = SkillLearningContract.Expand(Read(16384), restored)!;
        Assert.Equal(2, second.ReadExpansions);
        Assert.Throws<ProviderContextUnavailableException>(() => SkillLearningContract.Expand(Read(24576), second));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(40000), state));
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
