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
        var document = properties.GetProperty("candidates").GetProperty("items").GetProperty("properties");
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
        Assert.Equal(1, properties.GetProperty("refinement").GetProperty("items").GetProperty("properties").GetProperty("expectedRevision").GetProperty("minimum").GetInt32());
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
            candidates = new[] { candidate },
            evidenceRefs = new[] { Source.ToString("D") },
            refinement = Array.Empty<object>(),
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
                candidates = new[] { candidate },
                evidenceRefs = new[] { Source.ToString("D") },
                refinement = Array.Empty<object>(),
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
            candidates = new[] { SkillContractTests.Example },
            evidenceRefs = new[] { Source.ToString("D") },
            refinement = Array.Empty<object>(),
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var parsed = SkillLearningWorker.ParseCandidate(json, Evidence);
        Assert.NotNull(parsed.Candidate);
        Assert.Equal(Source.ToString("D"), Assert.Single(parsed.Refs));
        Assert.Null(parsed.ExistingSkillId);
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningWorker.ParseCandidate(json, []));
        var incomplete = JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Example with { Verify = [] } },
            evidenceRefs = new[] { Source.ToString("D") },
            refinement = Array.Empty<object>(),
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var invalid = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(incomplete, Evidence));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.candidates[0].verify; reason=invalid_procedure", invalid.Diagnostic("distill"));
    }

    [Theory]
    [InlineData("title", "false", "$.candidates[0].title")]
    [InlineData("procedure", "[{\"secret-field\":\"secret-value\"}]", "$.candidates[0].procedure[0]")]
    [InlineData("verify", "[null]", "$.candidates[0].verify[0]")]
    public void CandidateDiagnosticsPreserveOnlyValidatedSchemaPaths(string field, string value, string path)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Example },
            evidenceRefs = new[] { Source.ToString("D") },
            refinement = Array.Empty<object>(),
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json))!;
        payload["candidates"]![0]![field] = System.Text.Json.Nodes.JsonNode.Parse(value);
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
        Assert.Equal(0, SkillLearningContract.ReadsRemaining(second));
        // An exhausted allowance is a correctable submission error, not a held capacity failure.
        var exhausted = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(Read(24576), second));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.readRequests; reason=read_budget_exhausted", exhausted.Diagnostic("discovery"));
        Assert.Contains("0 of 2 remain", exhausted.Message);
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(40000), state));
    }

    [Fact]
    public void ReadsBeyondTheRemainingAllowanceAreCorrectableAndStatedToTheModel()
    {
        var other = Guid.NewGuid();
        var state = new SkillLearningState([new("tool", Source, DateTime.UtcNow, "hash", 40000), new("tool", other, DateTime.UtcNow, "hash", 40000)],
            [], 0, null, [], [], Reads: [new(Source.ToString("D"), 8192)], ReadExpansions: 1);
        var two = JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef = Source.ToString("D"), offset = 16384 }, new { sourceRef = other.ToString("D"), offset = 8192 } } });
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(two, state));
        Assert.Equal(SkillLearningContract.ReadBudgetReason, failure.Reason);
        Assert.Contains("Request at most 1", failure.Message);
        Assert.Equal(1, SkillLearningContract.ReadsRemaining(state));
        using var input = JsonDocument.Parse(SkillLearningWorker.DiscoveryInput(state, Evidence));
        Assert.Equal(1, input.RootElement.GetProperty("sourceReadsRemaining").GetInt32());
        foreach (var function in new[] { SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction, SkillLearningContract.ReviewFunction })
            Assert.Contains("sourceReadsRemaining", function.Parameters.GetProperty("properties").GetProperty("readRequests").GetProperty("description").GetString());
        Assert.Contains("sourceReadsRemaining states how many are left", SkillLearningContract.SystemPrompt);
    }

    [Fact]
    public void DiscoverySchemaAdvertisesEveryValidatorBound()
    {
        var properties = SkillLearningContract.DiscoveryFunction.Parameters.GetProperty("properties");
        var routine = properties.GetProperty("routines").GetProperty("items").GetProperty("properties");
        var unresolved = properties.GetProperty("unresolved");
        var open = unresolved.GetProperty("items").GetProperty("properties");
        foreach (var (field, bound) in new[]
        {
            (routine.GetProperty("operation"), $"Length: 1 to {SkillLearningContract.MaxOperationCharacters} Unicode characters."),
            (routine.GetProperty("avoidedDiscovery"), $"Length: 1 to {SkillLearningContract.MaxDetailCharacters} Unicode characters."),
            (routine.GetProperty("unknowns"), $"At most {SkillLearningContract.MaxDetailCharacters} Unicode characters."),
            (open.GetProperty("operation"), $"Length: 1 to {SkillLearningContract.MaxOperationCharacters} Unicode characters."),
            (open.GetProperty("missingEvidence"), $"Length: 1 to {SkillLearningContract.MaxDetailCharacters} Unicode characters.")
        })
        {
            Assert.EndsWith(bound, field.GetProperty("description").GetString());
            Assert.False(field.TryGetProperty("maxLength", out _));
        }
        Assert.StartsWith("Concise name of the reusable operation", routine.GetProperty("operation").GetProperty("description").GetString());
        Assert.Equal(SkillLearningContract.MaxOpenEvidenceRefs, open.GetProperty("evidenceRefs").GetProperty("maxItems").GetInt32());
        Assert.Contains($"at most {SkillLearningContract.MaxOpenEvidenceRefs} distinct evidence refs", unresolved.GetProperty("description").GetString());
        Assert.Equal(SkillLearningContract.MaxSourceReads, properties.GetProperty("readRequests").GetProperty("maxItems").GetInt32());
    }

    private static string DiscoveryJson(object[] routines, object[] unresolved) => JsonSerializer.Serialize(new
    {
        routines,
        unresolved,
        capacityExceeded = false,
        readRequests = Array.Empty<SkillLearningRead>()
    });

    [Fact]
    public void OverlongAndBlankDiscoveryFieldsAreReportedTogetherWithExactCounts()
    {
        // Lengths observed from Qwen3.8 Flash on TensorFold, whose named-function calls are not grammar-constrained.
        object Routine(int operation, string avoided) => new { operation = new string('x', operation), avoidedDiscovery = avoided, evidenceRefs = new[] { Source.ToString("D") }, unknowns = "" };
        var json = DiscoveryJson([Routine(1225, "Probe"), Routine(500, " "), Routine(919, "Probe")],
            [new { operation = "Inspect archive", evidenceRefs = new[] { Source.ToString("D") }, missingEvidence = "secret-value-" + new string('y', 1000) }]);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(json, Evidence));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.routines[0].operation; reason=string_too_long", failure.Diagnostic("discovery"));
        Assert.Equal(new SkillLearningViolation[]
        {
            new("$.routines[0].operation", "string_too_long", 1225, 500, 333),
            new("$.routines[1].avoidedDiscovery", "blank_string"),
            new("$.routines[2].operation", "string_too_long", 919, 500, 333),
            new("$.unresolved[0].missingEvidence", "string_too_long", 1013, 1000, 666)
        }, failure.Violations);
        var feedback = SkillLearningWorker.CorrectionFeedback("submit_skill_discovery", failure, 2);
        using var parsed = JsonDocument.Parse(feedback);
        Assert.Equal(4, parsed.RootElement.GetProperty("violations").GetArrayLength());
        Assert.Equal(1225, parsed.RootElement.GetProperty("violations")[0].GetProperty("actualCharacters").GetInt32());
        Assert.Equal(2, parsed.RootElement.GetProperty("sourceReadsRemaining").GetInt32());
        Assert.Contains("rewriteTargetCharacters", parsed.RootElement.GetProperty("correctiveAction").GetString());
        Assert.DoesNotContain("secret-value", feedback);
        Assert.DoesNotContain("xxxx", feedback);
        // Exactly at the bounds remains valid.
        Assert.Single(SkillLearningContract.Discovery(DiscoveryJson([Routine(500, new string('z', 1000))], []), Evidence).Routines);
    }

    [Fact]
    public void StructuralFailureCarriesAlreadyFoundTextViolationsAndExactReferenceIndex()
    {
        var json = DiscoveryJson(
            [new { operation = new string('x', 501), avoidedDiscovery = "Probe", evidenceRefs = new[] { Source.ToString("D") }, unknowns = "" },
             new { operation = "Inspect", avoidedDiscovery = "Probe", evidenceRefs = new[] { Source.ToString("D"), Guid.NewGuid().ToString("D") }, unknowns = "" }], []);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(json, Evidence));
        Assert.Equal("invalid_response:invalid_evidence; stage=discovery; path=$.routines[1].evidenceRefs[1]; reason=unknown_or_duplicate_reference", failure.Diagnostic("discovery"));
        Assert.Equal(new SkillLearningViolation[] { new("$.routines[0].operation", "string_too_long", 501, 500, 333) }, failure.Violations);
        Assert.Equal(new SkillLearningViolation[]
        {
            new("$.routines[1].evidenceRefs[1]", "unknown_or_duplicate_reference"),
            new("$.routines[0].operation", "string_too_long", 501, 500, 333)
        }, SkillLearningWorker.Defects(failure));
    }

    [Fact]
    public void UnresolvedReferencesBeyondTheRetainedOpenSourceBoundAreCorrectable()
    {
        var sources = Enumerable.Range(0, 10).Select(_ => new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "Verified", false)).ToArray();
        object Need(IEnumerable<SkillLearningEvidence> refs) => new { operation = "Inspect", evidenceRefs = refs.Select(item => item.Ref).ToArray(), missingEvidence = "Await readback" };
        // Each item is individually valid; together they exceed what SkillLearningStore can carry.
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(
            DiscoveryJson([], [Need(sources.Take(5)), Need(sources.Skip(5))]), sources));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.unresolved; reason=open_reference_count", failure.Diagnostic("discovery"));
        Assert.Contains("cite 10 distinct evidence refs; at most 8", failure.Message);
        Assert.Equal(2, SkillLearningContract.Discovery(DiscoveryJson([], [Need(sources.Take(5)), Need(sources.Skip(3).Take(5))]), sources).Unresolved.Length);
    }

    [Fact]
    public void ReviewIssueBoundsAreReportedTogether()
    {
        var token = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new
        {
            workToken = token.ToString("D"),
            approved = false,
            sourceFidelity = false,
            outcomeSupported = true,
            privacySafe = true,
            boundedApplicability = true,
            evidenceRefs = Array.Empty<string>(),
            issues = new[] { new string('x', 501), "Fine", " " },
            readRequests = Array.Empty<SkillLearningRead>()
        });
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(json, token, Evidence));
        Assert.Equal(new SkillLearningViolation[] { new("$.issues[0]", "string_too_long", 501, 500, 333), new("$.issues[2]", "blank_string") }, failure.Violations);
    }

    [Fact]
    public void CorrectionFeedbackStaysWithinItsBoundForEveryReachableViolation()
    {
        var refs = Enumerable.Range(0, SkillLearningContract.MaxOpenEvidenceRefs).Select(_ => new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "Verified", false)).ToArray();
        // Every string field one scalar over its bound, inside the 64 KiB response limit.
        var operation = new string('x', SkillLearningContract.MaxOperationCharacters + 1);
        var detail = new string('x', SkillLearningContract.MaxDetailCharacters + 1);
        var json = DiscoveryJson(
            Enumerable.Range(0, 4).Select(_ => (object)new { operation, avoidedDiscovery = detail, evidenceRefs = new[] { refs[0].Ref }, unknowns = detail }).ToArray(),
            Enumerable.Range(0, 4).Select(index => (object)new { operation, evidenceRefs = new[] { refs[index].Ref }, missingEvidence = detail }).ToArray());
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(json, refs));
        Assert.Equal(20, failure.Violations.Count);
        failure.Violations = SkillLearningWorker.Defects(new SkillLearningResponseException(SkillLearningFailure.InvalidEvidence, "x", reason: "unknown_or_duplicate_reference") { SchemaPath = "$.unresolved[3].evidenceRefs[31]", Violations = failure.Violations });
        var feedback = SkillLearningWorker.CorrectionFeedback("submit_skill_discovery", failure, SkillLearningContract.MaxSourceReads);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(feedback), 1, SkillLearningContract.MaxCorrectionFeedbackBytes);
        Assert.DoesNotContain("xxxx", feedback);
    }

    [Fact]
    public void EveryPrivateFunctionParameterHasOneTopLevelJsonType()
    {
        // TensorFold 0.6.1 decodes Qwen XML <parameter> text to JSON only for a single non-string
        // type; anyOf unions and nullable type lists arrive as raw strings Harness cannot accept.
        foreach (var function in new[] { SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction,
            SkillLearningContract.ReviewFunction, PersistentGoalLedgerContract.SubmissionFunction, GoalProgressSummary.Function })
            foreach (var parameter in function.Parameters.GetProperty("properties").EnumerateObject())
                Assert.True(parameter.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String,
                    $"{function.Name}.{parameter.Name} needs one top-level JSON type.");
    }

    [Fact]
    public void CandidateAndRefinementAreZeroOrOneItemArrays()
    {
        string Payload(object candidates, object refinement) => JsonSerializer.Serialize(new
        {
            candidates,
            evidenceRefs = new[] { Source.ToString("D") },
            refinement,
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var id = Guid.NewGuid();
        var refined = SkillLearningWorker.ParseCandidate(Payload(new[] { SkillContractTests.Example }, new[] { new { existingSkillId = id, expectedRevision = 2 } }), Evidence);
        Assert.Equal((id, 2), (refined.ExistingSkillId!.Value, refined.ExpectedRevision!.Value));
        var none = SkillLearningWorker.ParseCandidate(Payload(Array.Empty<object>(), Array.Empty<object>()), Evidence);
        Assert.Null(none.Candidate);
        Assert.Empty(none.Refs);
        // The raw-string shape an untyped parameter took through the XML decoder is rejected precisely.
        var stringified = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(
            Payload(JsonSerializer.Serialize(SkillContractTests.Example, SkillContract.Json), Array.Empty<object>()), Evidence));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.candidates; reason=array_count_or_type", stringified.Diagnostic("distill"));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.candidates; reason=array_count_or_type", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ParseCandidate(Payload(new[] { SkillContractTests.Example, SkillContractTests.Example }, Array.Empty<object>()), Evidence)).Diagnostic("distill"));
        Assert.Equal("invalid_response:candidate_mismatch; stage=distill; path=$.refinement[0]; reason=contract_violation", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ParseCandidate(Payload(new[] { SkillContractTests.Example }, new[] { new { existingSkillId = id, expectedRevision = 0 } }), Evidence)).Diagnostic("distill"));
    }

    [Theory]
    [InlineData("diagnostic", "provider_context_unavailable; stage=discovery; reason=provider_response", true)]
    [InlineData("diagnostic_transport", "provider_context_unavailable; stage=discovery; reason=transport", true)]
    [InlineData("measurement", "capacity_unavailable; stage=discovery; reason=prompt_measurement_limit", false)]
    [InlineData("window", "capacity_unavailable; stage=discovery; reason=evidence_window_bytes", false)]
    [InlineData("completion_transport", "provider_unavailable; stage=discovery; reason=transport", true)]
    [InlineData("completion_status", "provider_unavailable; stage=discovery; reason=transient_status", true)]
    [InlineData("completion_http", "provider_unavailable", false)]
    [InlineData("deadline", "provider_timeout", true)]
    [InlineData("store_invariant", "invalid_response:provider_protocol", false)]
    public void FailureClassificationSeparatesProviderAvailabilityFromCapacityBounds(string kind, string category, bool retry)
    {
        Exception exception = kind switch
        {
            "diagnostic" => new ProviderContextDiagnosticException("TensorFold v1/tokenize failed (HTTP 503)."),
            "diagnostic_transport" => new ProviderContextDiagnosticException("TensorFold context metadata or exact prompt counting was unavailable.", new HttpRequestException("refused")),
            "measurement" => new ProviderPromptMeasurementTooLargeException("too large"),
            "window" => new SkillLearningCapacityException(SkillLearningStore.EvidenceWindowReason, "Skill evidence window exceeds its byte bound; work remains held."),
            "completion_transport" => new ProviderUnavailableException("TensorFold completion is unavailable.", new IOException("reset")),
            "completion_status" => new ProviderTransientCompletionException(503),
            "completion_http" => new ProviderUnavailableException("TensorFold returned HTTP 400 (BadRequest)."),
            "deadline" => new OperationCanceledException(),
            _ => new ProviderProtocolException("Open skill routines exceed the retained source-reference bound.")
        };
        Assert.Equal((category, retry), SkillLearningWorker.Classify(exception, "discovery"));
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
