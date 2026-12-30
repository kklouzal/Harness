using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningTests
{
    private static readonly Guid Source = Guid.Parse("12345678-1234-1234-1234-123456789abc");
    private static readonly SkillLearningEvidence[] Evidence = [new(Source.ToString("D"), "tool", "Verified output", false)];
    private static readonly SkillLearningReferences References = new(Evidence);

    [Fact]
    public void PrivateStageContractsRequireGroundedUnresolvedEvidenceAndBoundedReads()
    {
        var functions = new[] { SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction, SkillLearningContract.ReviewFunction, SkillUsageReview.Function };
        Assert.Equal(new[] { "submit_skill_discovery", "submit_skill_candidate", "submit_skill_review", "submit_skill_usage_review" }, functions.Select(f => f.Name));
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
        Assert.Equal("invalid_response:invalid_evidence", Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(invalid, References)).Category);
    }

    [Theory]
    [InlineData("true", "capacity_exceeded", "capacity_exceeded")]
    [InlineData("\"secret-value\"", "invalid_response:invalid_schema", "expected_boolean")]
    public void CapacityDeclineIsDistinctFromMalformedFlag(string flag, string category, string reason)
    {
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"unresolved\":[],\"capacityExceeded\":" + flag + ",\"readRequests\":[]}", References));
        Assert.Equal(category, failure.Category);
        Assert.Equal($"{category}; stage=discovery; path=$.capacityExceeded; reason={reason}", failure.Diagnostic("discovery"));
        Assert.DoesNotContain("secret-value", failure.Diagnostic("discovery"));
    }

    // The instruction asks for the flag when more routines exist than fit, so the routines that came with it are kept.
    [Fact]
    public void RoutinesThatFitAreKeptWhenMoreExist()
    {
        var routine = new { operation = "Inspect archive", avoidedDiscovery = "Probe", evidenceRefs = new[] { Source.ToString("D") }, unknowns = "", kind = "technique" };
        var json = DiscoveryJson(Enumerable.Repeat<object>(routine, 4).ToArray(), []).Replace("\"capacityExceeded\":false", "\"capacityExceeded\":true");
        Assert.Equal(4, SkillLearningContract.Discovery(json, References).Routines.Length);
    }

    [Theory]
    [InlineData("{\"secret-field\":\"secret-value\"}", "unknown_field", "$")]
    [InlineData("{\"routines\":[{\"operation\":false,\"avoidedDiscovery\":\"x\",\"evidenceRefs\":[],\"unknowns\":\"\",\"kind\":\"technique\"}],\"unresolved\":[],\"capacityExceeded\":false,\"readRequests\":[]}", "invalid_string", "$.routines[0].operation")]
    [InlineData("{\"routines\":null,\"unresolved\":[],\"capacityExceeded\":true,\"readRequests\":[]}", "array_count_or_type", "$.routines")]
    public void DiagnosticsUseOnlySchemaPathsAndFixedReasons(string text, string reason, string path)
    {
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(text, References));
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
            Assert.Equal(name switch { "procedure" => 2, "verify" => 1, _ => 0 }, section.GetProperty("minItems").GetInt32());
            Assert.Equal(SkillContract.MaximumSectionItems, section.GetProperty("maxItems").GetInt32());
            Assert.False(section.GetProperty("items").TryGetProperty("minLength", out _));
            Assert.False(section.GetProperty("items").TryGetProperty("maxLength", out _));
            Assert.Contains($"Length: 1 to {SkillContract.MaximumItemCharacters} Unicode characters.", section.GetProperty("items").GetProperty("description").GetString());
        }
        Assert.False(properties.TryGetProperty("refinement", out _));
        Assert.Equal(1, properties.GetProperty("coveredBy").GetProperty("maxItems").GetInt32());
        Assert.Equal(0, SkillUsageReview.Function.Parameters.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("properties").GetProperty("index").GetProperty("minimum").GetInt32());
        var refs = new[]
        {
            properties.GetProperty("evidenceRefs"),
            SkillLearningContract.ReviewFunction.Parameters.GetProperty("properties").GetProperty("evidenceRefs"),
            SkillLearningContract.DiscoveryFunction.Parameters.GetProperty("properties").GetProperty("routines").GetProperty("items").GetProperty("properties").GetProperty("evidenceRefs")
        };
        Assert.All(refs, item => Assert.Equal(SkillLearningContract.MaxEvidenceRefs, item.GetProperty("maxItems").GetInt32()));
        var sources = Enumerable.Range(0, SkillLearningContract.MaxEvidenceRefs + 1)
            .Select(_ => new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "Verified", false)).ToArray();
        var references = new SkillLearningReferences(sources);
        var within = JsonSerializer.SerializeToElement(references.Evidence.Take(SkillLearningContract.MaxEvidenceRefs).Select(item => item.Ref));
        Assert.Equal(sources.Take(SkillLearningContract.MaxEvidenceRefs).Select(item => item.Ref), SkillLearningContract.Refs(within, references, true, "$.evidenceRefs", []));
        var overflow = JsonSerializer.SerializeToElement(references.Evidence.Select(item => item.Ref));
        Assert.Equal("invalid_response:invalid_evidence; stage=distill; path=$.evidenceRefs; reason=reference_count_or_type", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningContract.Refs(overflow, references, true, "$.evidenceRefs", [])).Diagnostic("distill"));
    }

    [Theory]
    [InlineData("{", "invalid_response:invalid_json")]
    [InlineData("{\"routines\":[],\"routines\":[]}", "invalid_response:invalid_schema")]
    public void ParserDiagnosticsAreFixedCodesWithoutResponseContent(string content, string category)
    {
        var error = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(content, References));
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
        var violations = new List<SkillLearningViolation>();
        Assert.Empty(SkillLearningContract.Refs(JsonSerializer.Deserialize<JsonElement>("[\"unknown\"]"), References, true, "$.evidenceRefs", violations));
        Assert.Equal([new SkillLearningViolation("$.evidenceRefs[0]", SkillLearningContract.UnknownReferenceReason)], violations);
        Assert.Equal("invalid_response:invalid_evidence; stage=review; path=$.evidenceRefs[0]; reason=unknown_reference",
            SkillLearningContract.Rejected(violations, References).Diagnostic("review"));
    }

    [Fact]
    public void DiscoveryNoCandidateIsSuccessfulAndUnresolvedWorkRemainsBounded()
    {
        var result = SkillLearningContract.Discovery("""
            {"routines":[],"unresolved":[{"operation":"Inspect archive","evidenceRefs":["12345678-1234-1234-1234-123456789abc"],"missingEvidence":"Await independent output readback"}],"capacityExceeded":false,"readRequests":[]}
            """, References);
        Assert.Empty(result.Routines);
        Assert.Single(result.Unresolved);
    }

    [Fact]
    public void DiscoveryRejectsInventedEvidenceAndDuplicateFields()
    {
        var bad = JsonSerializer.Serialize(new
        {
            routines = new[] { new { operation = "Inspect archive", avoidedDiscovery = "Identify unsafe links", evidenceRefs = new[] { Guid.NewGuid().ToString("D") }, unknowns = "", kind = "technique" } },
            unresolved = Array.Empty<SkillUnresolved>(),
            capacityExceeded = false,
            readRequests = Array.Empty<SkillLearningRead>()
        });
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Discovery(bad, References));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"routines\":[],\"unresolved\":[],\"capacityExceeded\":false}", References));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Discovery(
            "{\"routines\":[],\"unresolved\":[],\"capacityExceeded\":true}", References));
    }

    [Fact]
    public void CandidatePreservesExecutableEscapesThroughParsingAndRendering()
    {
        const string procedure = "Parse with csv.DictReader(io.StringIO(text.removeprefix('\\ufeff'))).";
        var candidate = SkillContractTests.Example with { Procedure = [procedure] };
        var json = JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Candidate(candidate) },
            evidenceRefs = new[] { Source.ToString("D") },
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var parsed = SkillLearningWorker.ParseCandidate(json, References);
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
            var candidate = SkillContractTests.Candidate(SkillContractTests.Example);
            var text = new string('x', length);
            candidate[field] = array ? JsonSerializer.SerializeToNode(new[] { text }) : JsonSerializer.SerializeToNode(text);
            var json = JsonSerializer.Serialize(new
            {
                candidates = new[] { candidate },
                evidenceRefs = new[] { Source.ToString("D") },
                readRequests = Array.Empty<SkillLearningRead>()
            }, SkillContract.Json);
            if (length == maximum) Assert.NotNull(SkillLearningWorker.ParseCandidate(json, References).Candidate);
            else Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(json, References));
        }
    }

    [Fact]
    public void CandidateRequiresCompleteProcedureAndSuppliedEvidence()
    {
        var json = JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) },
            evidenceRefs = new[] { Source.ToString("D") },
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var parsed = SkillLearningWorker.ParseCandidate(json, References);
        Assert.NotNull(parsed.Candidate);
        Assert.Equal(Source.ToString("D"), Assert.Single(parsed.Refs));
        Assert.Null(parsed.ExistingSkillId);
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningWorker.ParseCandidate(json, new SkillLearningReferences([])));
        var incomplete = JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example with { Verify = [] }) },
            evidenceRefs = new[] { Source.ToString("D") },
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json);
        var invalid = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(incomplete, References));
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
            candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) },
            evidenceRefs = new[] { Source.ToString("D") },
            readRequests = Array.Empty<SkillLearningRead>()
        }, SkillContract.Json))!;
        payload["candidates"]![0]![field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(payload.ToJsonString(), References));
        Assert.Equal($"invalid_response:invalid_schema; stage=distill; path={path}; reason=invalid_procedure", failure.Diagnostic("distill"));
        Assert.DoesNotContain("secret", failure.Diagnostic("distill"));
    }

    [Theory]
    [InlineData(true, "", true)]
    [InlineData(false, "", false)]
    [InlineData(true, "Executable literal differs from the evidence.", false)]
    public void IndependentReviewRequiresEveryCheckAndNoIssuesWithoutAnEchoedToken(bool privacy, string issues, bool expected)
    {
        var json = JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(sourceFidelity: true, outcomeSupported: true, privacySafe: privacy, boundedApplicability: true),
            evidenceRefs = new[] { Source.ToString("D") },
            issues = issues.Length == 0 ? Array.Empty<string>() : new[] { issues },
            readRequests = Array.Empty<SkillLearningRead>()
        });
        var review = SkillLearningContract.Review(json, References);
        Assert.Equal(expected, review.Approved);
        Assert.Equal(expected ? [Source.ToString("D")] : [], review.Refs);
        // Production reviews failed when gemma4 lengthened or altered an echoed work token; none is asked for or accepted.
        var echoed = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(json)!;
        echoed["workToken"] = Guid.NewGuid().ToString("D");
        Assert.Equal("invalid_response:invalid_schema; stage=review; path=$; reason=unknown_field",
            Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(echoed.ToJsonString(), References)).Diagnostic("review"));
        Assert.DoesNotContain("workToken", SkillLearningContract.ReviewFunction.Parameters.GetRawText());
    }

    [Fact]
    public void ReviewIssuesRequireAFewNonemptyStringsOfAnyLength()
    {
        string Response(object issues) => JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(sourceFidelity: true, outcomeSupported: true, privacySafe: true, boundedApplicability: true),
            evidenceRefs = new[] { Source.ToString("D") },
            issues,
            readRequests = Array.Empty<SkillLearningRead>()
        });
        foreach (var invalid in new object[] { "", new[] { "" }, new[] { " " }, new string?[] { null },
            Enumerable.Repeat("Defect", SkillLearningContract.MaxReviewIssues + 1).ToArray() })
            Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(Response(invalid), References));
        // An issue decides by being there; its text is not kept, so a long one is not worth another call.
        var lengthy = Enumerable.Repeat(new string('x', 2 * SkillLearningContract.MaxReviewIssueCharacters), SkillLearningContract.MaxReviewIssues).ToArray();
        Assert.False(SkillLearningContract.Review(Response(lengthy), References).Approved);
        // Nothing reads a refusal's citations, so an unknown one is not worth another call either.
        Assert.False(SkillLearningContract.Review(Response(new[] { "Defect" }).Replace(Source.ToString("D"), "no such handle"), References).Approved);
        Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(Response(Array.Empty<string>()).Replace(Source.ToString("D"), "no such handle"), References));
    }

    [Fact]
    public void TypedInternalAppendIsExcludedWithoutRemovingUserSteeringOrBreakingUnicode()
    {
        const string content = "A😀BCinternalUSER";
        MessageInputSpan[] spans = [new(4, 12, "internal_wake"), new(12, 16, "user_steering")];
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
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(content, state, References));
        Assert.Equal("invalid_response:invalid_schema", failure.Category);
    }

    [Fact]
    public void SourceReadsAreBoundedPersistedAndCannotInventAnOffset()
    {
        var state = new SkillLearningState([new("tool", Source, DateTime.UtcNow, "hash", 40000)], [], 0, null, [], []);
        string Read(int offset) => JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef = "e1", offset } } });
        var first = SkillLearningContract.Expand(Read(8192), state, References)!;
        Assert.Equal(1, first.ReadExpansions);
        // The durable read keeps the exact source UUID, not the model-facing handle.
        Assert.Equal(new SkillLearningRead(Source.ToString("D"), 8192), Assert.Single(first.Reads!));
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(8192), first, References));
        var restored = JsonSerializer.Deserialize<SkillLearningState>(JsonSerializer.Serialize(first))!;
        var second = SkillLearningContract.Expand(Read(16384), restored, References)!;
        Assert.Equal(2, second.ReadExpansions);
        Assert.Equal(0, SkillLearningContract.ReadsRemaining(second));
        // An exhausted allowance is a correctable submission error, not a held capacity failure.
        var exhausted = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(Read(24576), second, References));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.readRequests; reason=read_budget_exhausted", exhausted.Diagnostic("discovery"));
        Assert.Contains("0 of 2 remain", exhausted.Message);
        Assert.ThrowsAny<ProviderProtocolException>(() => SkillLearningContract.Expand(Read(40000), state, References));
    }

    [Fact]
    public void ReadsBeyondTheRemainingAllowanceAreCorrectableAndStatedToTheModel()
    {
        var other = Guid.NewGuid();
        var state = new SkillLearningState([new("tool", Source, DateTime.UtcNow, "hash", 40000), new("tool", other, DateTime.UtcNow, "hash", 40000)],
            [], 0, null, [], [], Reads: [new(Source.ToString("D"), 8192)], ReadExpansions: 1);
        var two = JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef = "e1", offset = 16384 }, new { sourceRef = "e2", offset = 8192 } } });
        var references = new SkillLearningReferences([.. Evidence, new(other.ToString("D"), "tool", "Other output", true)]);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(two, state, references));
        Assert.Equal(SkillLearningContract.ReadBudgetReason, failure.Reason);
        Assert.Contains("Request at most 1", failure.Message);
        Assert.Equal(1, SkillLearningContract.ReadsRemaining(state));
        using var input = JsonDocument.Parse(SkillLearningWorker.DiscoveryInput(state, references));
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
        Assert.Contains($"at most {SkillLearningContract.MaxOpenEvidenceRefs} distinct evidence handles", unresolved.GetProperty("description").GetString());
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
        object Routine(int operation, string avoided) => new { operation = new string('x', operation), avoidedDiscovery = avoided, evidenceRefs = new[] { Source.ToString("D") }, unknowns = "", kind = "technique" };
        var json = DiscoveryJson([Routine(1225, "Probe"), Routine(500, " "), Routine(919, "Probe")],
            [new { operation = "Inspect archive", evidenceRefs = new[] { Source.ToString("D") }, missingEvidence = "secret-value-" + new string('y', 1000) }]);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(json, References));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.routines[0].operation; reason=string_too_long", failure.Diagnostic("discovery"));
        Assert.Equal(new SkillLearningViolation[]
        {
            new("$.routines[0].operation", "string_too_long", 1225, 500, 333),
            new("$.routines[1].avoidedDiscovery", "blank_string"),
            new("$.routines[2].operation", "string_too_long", 919, 500, 333),
            new("$.unresolved[0].missingEvidence", "string_too_long", 1013, 1000, 666)
        }, failure.Violations);
        var feedback = SkillLearningWorker.CorrectionFeedback("submit_skill_discovery", failure, 2, References);
        using var parsed = JsonDocument.Parse(feedback);
        Assert.Equal(4, parsed.RootElement.GetProperty("violations").GetArrayLength());
        Assert.Equal(1225, parsed.RootElement.GetProperty("violations")[0].GetProperty("actualCharacters").GetInt32());
        Assert.Equal(2, parsed.RootElement.GetProperty("sourceReadsRemaining").GetInt32());
        Assert.Contains("rewriteTargetCharacters", parsed.RootElement.GetProperty("correctiveAction").GetString());
        Assert.DoesNotContain("secret-value", feedback);
        Assert.DoesNotContain("xxxx", feedback);
        // Exactly at the bounds remains valid.
        Assert.Single(SkillLearningContract.Discovery(DiscoveryJson([Routine(500, new string('z', 1000))], []), References).Routines);
    }

    [Fact]
    public void StructuralFailureCarriesAlreadyFoundTextViolationsAndExactReferenceIndex()
    {
        var json = DiscoveryJson(
            [new { operation = new string('x', 501), avoidedDiscovery = "Probe", evidenceRefs = new[] { Source.ToString("D") }, unknowns = "", kind = "technique" },
             new { operation = "Inspect", avoidedDiscovery = "Probe", evidenceRefs = new[] { Source.ToString("D"), Guid.NewGuid().ToString("D") }, unknowns = "", kind = "technique" }], []);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(json, References));
        // Grounding is the primary diagnostic; every violation is still reported in document order.
        Assert.Equal("invalid_response:invalid_evidence; stage=discovery; path=$.routines[1].evidenceRefs[1]; reason=unknown_reference", failure.Diagnostic("discovery"));
        SkillLearningViolation[] expected = [new("$.routines[0].operation", "string_too_long", 501, 500, 333), new("$.routines[1].evidenceRefs[1]", "unknown_reference")];
        Assert.Equal(expected, failure.Violations);
        Assert.Equal(expected, SkillLearningWorker.Defects(failure));
        Assert.Contains("(e1)", failure.Message);
        Assert.Contains("One text field", failure.Message);
    }

    [Fact]
    public void UnresolvedReferencesBeyondTheRetainedOpenSourceBoundAreCorrectable()
    {
        var references = new SkillLearningReferences(Enumerable.Range(0, 10).Select(_ => new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "Verified", false)).ToArray());
        object Need(IEnumerable<SkillLearningEvidence> refs) => new { operation = "Inspect", evidenceRefs = refs.Select(item => item.Ref).ToArray(), missingEvidence = "Await readback" };
        var handles = references.Evidence;
        // Each item is individually valid; together they exceed what SkillLearningStore can carry.
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(
            DiscoveryJson([], [Need(handles.Take(5)), Need(handles.Skip(5))]), references));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.unresolved; reason=open_reference_count", failure.Diagnostic("discovery"));
        Assert.Contains("cite 10 distinct evidence handles; at most 8", failure.Message);
        Assert.Equal(2, SkillLearningContract.Discovery(DiscoveryJson([], [Need(handles.Take(5)), Need(handles.Skip(3).Take(5))]), references).Unresolved.Length);
        // One item citing more distinct sources than the scope can carry names that array.
        var single = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(DiscoveryJson([], [Need(handles.Take(9))]), references));
        Assert.Equal("invalid_response:invalid_schema; stage=discovery; path=$.unresolved[0].evidenceRefs; reason=reference_count", single.Diagnostic("discovery"));
    }

    [Fact]
    public void MissingRequiredFieldsAreNamedInTheCorrection()
    {
        // Production review job 7da91c9e was held at path=$ reason=missing_field without naming the field.
        var json = JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(sourceFidelity: true, outcomeSupported: true, privacySafe: true, boundedApplicability: true),
            evidenceRefs = new[] { "e1" }
        });
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(json, References));
        Assert.Equal("invalid_response:invalid_schema; stage=review; path=$; reason=missing_field", failure.Diagnostic("review"));
        Assert.Contains("omitted required fields: issues, readRequests.", failure.Message);
    }

    [Fact]
    public void EveryBlankReviewIssueIsReportedTogether()
    {
        var json = JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(sourceFidelity: false, outcomeSupported: true, privacySafe: true, boundedApplicability: true),
            evidenceRefs = Array.Empty<string>(),
            issues = new[] { "", new string('x', 501), " " },
            readRequests = Array.Empty<SkillLearningRead>()
        });
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Review(json, References));
        Assert.Equal(new SkillLearningViolation[] { new("$.issues[0]", "blank_string"), new("$.issues[2]", "blank_string") }, failure.Violations);
    }

    [Fact]
    public void CorrectionFeedbackStaysWithinItsBoundForEveryReachableViolation()
    {
        var sources = Enumerable.Range(0, SkillLearningContract.MaxSources).Select(_ => new SkillLearningEvidence(Guid.NewGuid().ToString("D"), "tool", "Verified", true)).ToArray();
        var references = new SkillLearningReferences(sources);
        // Every string field one scalar over its bound and every reference list full of unknown
        // values plus every correction kind, inside the 64 KiB response limit.
        var operation = new string('x', SkillLearningContract.MaxOperationCharacters + 1);
        var detail = new string('x', SkillLearningContract.MaxDetailCharacters + 1);
        string[] Unknown(int count) => Enumerable.Range(0, count).Select(index => $"{index:D8}-xxxx-xxxx-xxxx-xxxxxxxxxxxx").ToArray();
        string[] routineRefs = [sources[0].Ref, "E2", "e1", .. Unknown(SkillLearningContract.MaxEvidenceRefs - 3)];
        var json = DiscoveryJson(
            Enumerable.Range(0, 4).Select(_ => (object)new { operation, avoidedDiscovery = detail, evidenceRefs = routineRefs, unknowns = detail, kind = "technique" }).ToArray(),
            Enumerable.Range(0, 4).Select(_ => (object)new { operation, evidenceRefs = Unknown(SkillLearningContract.MaxOpenEvidenceRefs), missingEvidence = detail }).ToArray());
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(json), 1, SkillLearningContract.MaxResponseBytes);
        var corrections = new SkillLearningCorrections();
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(json, references, corrections));
        Assert.Equal(20 + SkillLearningContract.MaxListedReferenceViolations, failure.Violations.Count);
        Assert.Equal(3, corrections.Notes()!.Length);
        var budget = new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "Requested 2 source reads, but 0 of 2 remain for this evidence snapshot. Fragments already read are appended in evidence Content. Submit the final result now with readRequests:[]; do not assert unseen content.",
            reason: SkillLearningContract.ReadBudgetReason)
        { SchemaPath = "$.readRequests", Violations = SkillLearningWorker.Defects(failure) };
        foreach (var rejected in new[] { failure, budget })
        {
            var feedback = SkillLearningWorker.CorrectionFeedback("submit_skill_discovery", rejected, SkillLearningContract.MaxSourceReads, references, corrections);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(feedback), 1, SkillLearningContract.MaxCorrectionFeedbackBytes);
            Assert.DoesNotContain("xxxx", feedback);
            Assert.Contains("e1 to e40", feedback);
        }
    }

    [Fact]
    public void EveryPrivateFunctionParameterHasOneTopLevelJsonType()
    {
        // TensorFold 0.6.1 decodes Qwen XML <parameter> text to JSON only for a single non-string
        // type; anyOf unions and nullable type lists arrive as raw strings Harness cannot accept.
        foreach (var function in new[] { SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction,
            SkillLearningContract.ReviewFunction, SkillUsageReview.Function })
            foreach (var parameter in function.Parameters.GetProperty("properties").EnumerateObject())
                Assert.True(parameter.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String,
                    $"{function.Name}.{parameter.Name} needs one top-level JSON type.");
    }

    private static string Distilled(object candidates, object? coveredBy = null) => JsonSerializer.Serialize(new
    {
        candidates,
        evidenceRefs = new[] { Source.ToString("D") },
        coveredBy = coveredBy ?? Array.Empty<string>(),
        readRequests = Array.Empty<SkillLearningRead>()
    }, SkillContract.Json);

    private static object Op(string op, string section, int index, string text = "", string reason = "none") => new { op, section, index, text, reason };

    private static StoredSkill Stored(Guid id, int revision, SkillDocument? document = null) =>
        new(id, revision, "hash", document ?? SkillContractTests.Example, SkillContract.Render(document ?? SkillContractTests.Example), "evidence_reviewed");

    // The library comes first: a routine a related skill (active or learning) already describes names it in coveredBy and
    // is not learned again; distillation proposes no refinements (they come from usage reviews only).
    [Fact]
    public void CandidateAndCoveredByAreZeroOrOneItemArrays()
    {
        var none = SkillLearningWorker.ParseCandidate(Distilled(Array.Empty<object>()), References);
        Assert.Null(none.Candidate);
        Assert.Empty(none.Refs);
        // coveredBy omitted means [].
        Assert.NotNull(SkillLearningWorker.ParseCandidate(JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) },
            evidenceRefs = new[] { Source.ToString("D") },
            readRequests = Array.Empty<object>()
        }, SkillContract.Json), References).Candidate);
        // The raw-string shape an untyped parameter took through the XML decoder is rejected precisely.
        var stringified = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(
            Distilled(JsonSerializer.Serialize(SkillContractTests.Example, SkillContract.Json)), References));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.candidates; reason=array_count_or_type", stringified.Diagnostic("distill"));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.candidates; reason=array_count_or_type", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ParseCandidate(Distilled(new[] { SkillContractTests.Candidate(SkillContractTests.Example), SkillContractTests.Candidate(SkillContractTests.Example) }), References)).Diagnostic("distill"));
        // A refinement item is no longer part of the contract.
        Assert.Equal("unknown_field", Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(JsonSerializer.Serialize(new
        {
            candidates = Array.Empty<object>(),
            evidenceRefs = new[] { Source.ToString("D") },
            refinement = Array.Empty<object>(),
            readRequests = Array.Empty<object>()
        }), References)).Reason);

        var id = Guid.NewGuid();
        var related = new[] { Stored(id, 3) };
        var covered = SkillLearningWorker.ParseCandidate(Distilled(Array.Empty<object>(), new[] { id.ToString("D") }), References, related: related);
        Assert.Equal(id, covered.CoveredBy);
        Assert.Null(covered.Candidate);
        var unrelated = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(Distilled(Array.Empty<object>(), new[] { Guid.NewGuid().ToString("D") }), References, related: related));
        Assert.Equal("invalid_response:candidate_mismatch; stage=distill; path=$.coveredBy[0]; reason=covered_not_related", unrelated.Diagnostic("distill"));
        Assert.Contains(id.ToString("D"), unrelated.Message);
        Assert.Contains("No related skills", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ParseCandidate(Distilled(Array.Empty<object>(), new[] { id.ToString("D") }), References, related: [])).Message);
        Assert.Equal("covered_with_candidate", Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(
            Distilled(new[] { SkillContractTests.Candidate(SkillContractTests.Example) }, new[] { id.ToString("D") }), References, related: related)).Reason);
    }

    // Only a new skill rests on the citations, and nobody reads the author's statement of its worth beyond what it counts: neither
    // costs a correction, which reads the evidence again.
    [Fact]
    public void WhatNothingReadsDoesNotCostADistillation()
    {
        var id = Guid.NewGuid();
        string Without(string[] refs, params string[] coveredBy) => JsonSerializer.Serialize(new
        { candidates = Array.Empty<object>(), evidenceRefs = refs, coveredBy, readRequests = Array.Empty<object>() });
        Assert.Equal(id, SkillLearningWorker.ParseCandidate(Without([], id.ToString("D")), References, related: [Stored(id, 3)]).CoveredBy);
        Assert.Null(SkillLearningWorker.ParseCandidate(Without(["e99"]), References).Candidate);
        Assert.Null(SkillUsageReview.Parse("""{"operations":[],"evidenceRefs":["e99"],"readRequests":[]}""", References, Stored(id, 3)).Candidate);

        var candidate = SkillContractTests.Candidate(SkillContractTests.Example);
        candidate["nonObvious"] = new System.Text.Json.Nodes.JsonArray(new string('x', 5_000), "Links escape too.");
        candidate["reusableBeyond"] = new string('y', 5_000);
        var parsed = SkillLearningWorker.ParseCandidate(Distilled(new[] { candidate }), References);
        Assert.Equal((2, SkillContractTests.Example.Title), (parsed.NonObvious, parsed.Candidate!.Title));
        candidate["nonObvious"] = new System.Text.Json.Nodes.JsonArray(" ");
        Assert.Equal("blank_string", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ParseCandidate(Distilled(new[] { candidate }), References)).Reason);
        candidate["nonObvious"] = new System.Text.Json.Nodes.JsonArray("Links escape too.");
        Assert.Equal("reference_count_or_type", Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(
            Distilled(new[] { candidate }).Replace($"\"{Source:D}\"", ""), References)).Reason);
    }

    // The usage review is the only source of refinements (round 14): typed operations against the reviewed revision,
    // applied by Harness, rewording discarded, an unexplained removal refused; a skill can no longer be reworded or narrowed
    // as a whole document.
    [Fact]
    public void UsageReviewOperationsApplyToTheRevisionAndDiscardRewording()
    {
        var skill = Stored(Guid.NewGuid(), 4);
        string Json(object[] operations, bool cite = true) => JsonSerializer.Serialize(new
        {
            operations,
            evidenceRefs = cite ? new[] { Source.ToString("D") } : [],
            readRequests = Array.Empty<object>()
        });
        DistilledCandidate Parse(params object[] operations) => SkillUsageReview.Parse(Json(operations), References, skill);
        var current = SkillContractTests.Example;

        var added = Parse(Op("add", "procedure", 1, "Reject members whose type is a symbolic link (tarfile.TarInfo.issym())."),
            Op("replace", "verify", 0, "Run tar -tvf on the archive and check every path is relative."));
        Assert.Equal([current.Procedure[0], "Reject members whose type is a symbolic link (tarfile.TarInfo.issym()).", current.Procedure[1]], added.Candidate!.Procedure);
        Assert.Equal(["Run tar -tvf on the archive and check every path is relative."], added.Candidate.Verify);
        Assert.Equal((current.Title, current.Summary), (added.Candidate.Title, added.Candidate.Summary));
        Assert.Equal(current.Avoid, added.Candidate.Avoid);
        Assert.Equal((skill.Id, 4, 0), (added.ExistingSkillId!.Value, added.ExpectedRevision!.Value, added.RewordingOps));

        // Rewording (same words, no new literal) and restating an existing item are discarded; nothing left is no change.
        var reworded = Parse(Op("replace", "procedure", 0, "Before extracting, list the members."), Op("add", "avoid", 1, "Do not trust the archive paths."));
        Assert.Equal(2, reworded.RewordingOps);
        Assert.Null(reworded.Candidate);
        Assert.Null(SkillUsageReview.Parse(Json([], cite: false), References, skill).Candidate);
        Assert.Equal("reference_count_or_type", Assert.Throws<SkillLearningResponseException>(() =>
            SkillUsageReview.Parse(Json([Op("add", "verify", 1, "Run tar -tvf again.")], cite: false), References, skill)).Reason);

        // A removal needs a reason the evidence supports; one with a reason applies.
        var unexplained = Assert.Throws<SkillLearningResponseException>(() => Parse(Op("remove", "avoid", 0)));
        Assert.Equal("invalid_response:invalid_schema; stage=distill; path=$.operations[0].reason; reason=removal_reason", unexplained.Diagnostic("distill"));
        Assert.Empty(Parse(Op("remove", "avoid", 0, reason: "contradicted_by_evidence")).Candidate!.Avoid);

        foreach (var (operation, reason) in new[]
        {
            (Op("replace", "procedure", 2, "x"), "invalid_index"),
            (Op("add", "useWhen", 0, "x"), "invalid_index"),
            (Op("rename", "procedure", 0, "x"), "invalid_operation"),
            (Op("add", "title", 0, "x"), "invalid_section"),
            (Op("replace", "procedure", 0, ""), "blank_string"),
        })
            Assert.Equal(reason, Assert.Throws<SkillLearningResponseException>(() => Parse(operation)).Reason);
        Assert.Equal("duplicate_index", Assert.Throws<SkillLearningResponseException>(() =>
            Parse(Op("remove", "procedure", 0, reason: "unsafe"), Op("replace", "procedure", 0, "Use bsdtar --safe-writes."))).Reason);
        // Applied items still obey the text rules of a new skill.
        Assert.Equal("negative_tool_claim", Assert.Throws<SkillLearningResponseException>(() => Parse(Op("add", "avoid", 1, "tar --list does not work on zip files."))).Reason);
        // The input numbers each item, so an index names it.
        var references = new SkillLearningReferences([new(Source.ToString("D"), "tool", "x", false)]);
        using var input = JsonDocument.Parse(SkillUsageReview.Input(new([], [], 0, null, [], []), new(skill.Id, 4, [new("failed_step", [Source.ToString("D")])]), skill, references));
        Assert.Equal(1, input.RootElement.GetProperty("skill").GetProperty("sections").GetProperty("procedure")[1].GetProperty("index").GetInt32());
        Assert.Equal("e1", input.RootElement.GetProperty("uses")[0].GetProperty("evidenceRefs")[0].GetString());
    }

    [Theory]
    [InlineData("Restore the build from commit 4f9c2a1b7d", "title_names_instance")]
    [InlineData("Fix port 8943 clash seen on 2026-11-07", "title_names_instance")]
    [InlineData("Handle issue #4312 timeout", "title_names_instance")]
    [InlineData("Serve a page from http://127.0.0.1:8944/app", "title_names_instance")]
    [InlineData("Summarise <|\"|> output", "template_markup")]
    public void CandidateTextRulesAreCorrectionsNamingTheField(string title, string reason)
    {
        var json = Distilled(new[] { SkillContractTests.Candidate(SkillContractTests.Example with { Title = title }) }, Array.Empty<object>());
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(json, References));
        Assert.Equal(SkillLearningFailure.InvalidSchema, failure.Failure);
        Assert.Equal(new SkillLearningViolation("$.candidates[0].title", reason), Assert.Single(failure.Violations));
        Assert.Contains(SkillLearningContract.TextRules[reason], failure.Message);
        Assert.True(SkillLearningWorker.IsCorrectable(failure));
        var avoid = Assert.Throws<SkillLearningResponseException>(() => SkillLearningWorker.ParseCandidate(Distilled(new[] { SkillContractTests.Candidate(
            SkillContractTests.Example with { Avoid = ["Use tar.", "The playwright_page network action doesn't work."] }) }, Array.Empty<object>()), References));
        Assert.Equal(new SkillLearningViolation("$.candidates[0].avoid[1]", "negative_tool_claim"), Assert.Single(avoid.Violations));
        // A class-level title with ordinary words and an imperative pitfall pass.
        Assert.NotNull(SkillLearningWorker.ParseCandidate(Distilled(new[] { SkillContractTests.Candidate(SkillContractTests.Example with
            { Title = "Serve local HTML over HTTP for a browser tool", Avoid = ["Do not pass file:// URLs, because the tool accepts only http(s)."] }) }, Array.Empty<object>()), References).Candidate);
    }

    // Retired production skills: persona styles, word-problem answers, single-tool wrappers, context-window habits, all
    // cited only messages or one tool call. Deterministic admission keeps these from review whatever the model says.
    [Fact]
    public void AdmissionDropsCandidatesThatAreNotWorthASkill()
    {
        SkillLearningEvidence Item(string reference, string kind, string origin) => new(reference, kind, "content", false, origin);
        IReadOnlyList<SkillLearningEvidence> evidence = [Item("m", "message", "user_request"), Item("t", "tool", "tool_result"),
            Item("d", "tool", "delegation_control"), Item("j", "job", "execution_job")];
        DistilledCandidate Candidate(string[] refs, string kind = "technique", int nonObvious = 1, SkillDocument? document = null) =>
            new(document ?? SkillContractTests.Example, refs, null, null, kind, nonObvious);
        Assert.Null(SkillLearningWorker.Admit(Candidate(["m", "t"]), evidence));
        Assert.Null(SkillLearningWorker.Admit(Candidate(["j"]), evidence));
        Assert.Equal("no_execution_evidence", SkillLearningWorker.Admit(Candidate(["m"]), evidence));
        Assert.Equal("no_execution_evidence", SkillLearningWorker.Admit(Candidate(["d", "m"]), evidence));
        Assert.Equal("kind_conversation_or_persona", SkillLearningWorker.Admit(Candidate(["t"], "conversation_or_persona"), evidence));
        Assert.Equal("kind_single_tool_request", SkillLearningWorker.Admit(Candidate(["t"], "single_tool_request"), evidence));
        Assert.Equal("nothing_non_obvious", SkillLearningWorker.Admit(Candidate(["t"], nonObvious: 0), evidence));
        Assert.Equal("single_step", SkillLearningWorker.Admit(Candidate(["t"], document: SkillContractTests.Example with { Procedure = ["Call cloak_music with the song."] }), evidence));
        Assert.Equal("no_candidate", SkillLearningWorker.Admit(new(null, [], null, null), evidence));

        SkillRoutine Routine(string kind, params string[] refs) => new("Inspect archive", "Probe", refs, "", kind);
        var admitted = SkillLearningWorker.AdmitRoutines([Routine("troubleshooting_fix", "t"), Routine("answer_or_explanation", "t"),
            Routine("workaround", "m"), Routine("technique", "m", "j"), new SkillRoutine("Saved before kinds", "Probe", ["t"], "")], evidence);
        Assert.Equal(3, admitted.Admitted.Length);
        Assert.Equal(["kind_answer_or_explanation", "no_execution_evidence"], admitted.Dropped.Select(item => item.Reason));
        Assert.Equal("invalid_kind", Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(JsonSerializer.Serialize(new
        {
            routines = new[] { new { operation = "Inspect", avoidedDiscovery = "Probe", evidenceRefs = new[] { Source.ToString("D") }, unknowns = "", kind = "skill" } },
            unresolved = Array.Empty<object>(),
            capacityExceeded = false,
            readRequests = Array.Empty<object>()
        }), References)).Reason);
    }

    // A window Dreaming's skill review flagged (dreaming:<kind>) is judged by the usual bar, except that a prose kind may
    // rest on the user's own message instead of execution evidence, and a method the user stated (procedure_taught, or an
    // explicit_request found afterwards) need not show its outcome in a tool result. Only skill_save ("requested") is the
    // user's decision: it alone skips worthiness and publishes active.
    [Fact]
    public void DreamingFlagsRelaxAdmissionAndReviewOnlyForProseAndStatedMethods()
    {
        string Dreaming(string kind) => SkillLearningStore.DreamFlagPrefix + kind;
        Assert.True(SkillLearningWorker.UserAsked("requested"));
        foreach (var flag in new[] { Dreaming("explicit_request"), Dreaming("procedure_taught"), "audit", null })
            Assert.False(SkillLearningWorker.UserAsked(flag));
        Assert.Equal([Dreaming("explicit_request"), Dreaming("procedure_taught")],
            DreamSkillStage.Kinds.Select(Dreaming).Where(SkillLearningWorker.UserStated));
        Assert.Equal(DreamSkillStage.ProseKinds.Select(Dreaming), DreamSkillStage.Kinds.Select(Dreaming).Where(SkillLearningWorker.ProseFlag));
        foreach (var flag in new[] { "requested", "audit", SkillLearningStore.PassedOverFlag, "queued:" + Dreaming("correction"), null })
            Assert.False(SkillLearningWorker.ProseFlag(flag) || SkillLearningWorker.UserStated(flag));

        SkillLearningEvidence Item(string reference, string kind, string origin) => new(reference, kind, "content", false, origin);
        IReadOnlyList<SkillLearningEvidence> evidence = [Item("m", "message", "user_request"), Item("a", "message", "assistant_report"),
            Item("o", "message", "delegated_instruction"), Item("t", "tool", "tool_result")];
        DistilledCandidate Candidate(string[] refs, string kind = "technique", int nonObvious = 1) =>
            new(SkillContractTests.Example, refs, null, null, kind, nonObvious);
        // The user's own message stands in for execution only under a prose flag; an assistant's or a delegated one never.
        Assert.Equal("no_execution_evidence", SkillLearningWorker.Admit(Candidate(["m"]), evidence));
        Assert.Null(SkillLearningWorker.Admit(Candidate(["m"]), evidence, userEvidence: true));
        Assert.Equal("no_execution_evidence", SkillLearningWorker.Admit(Candidate(["a", "o"]), evidence, userEvidence: true));
        // Every other rule still applies.
        Assert.Equal("kind_conversation_or_persona", SkillLearningWorker.Admit(Candidate(["m"], "conversation_or_persona"), evidence, userEvidence: true));
        Assert.Equal("nothing_non_obvious", SkillLearningWorker.Admit(Candidate(["m"], nonObvious: 0), evidence, userEvidence: true));
        var routines = SkillLearningWorker.AdmitRoutines([new("Outline scenes", "Beats", ["m"], "", "technique"),
            new("Outline scenes", "Beats", ["a"], "", "technique"), new("Chat", "None", ["m"], "", "conversation_or_persona")], evidence, userEvidence: true);
        Assert.Equal(["m"], Assert.Single(routines.Admitted).EvidenceRefs);
        Assert.Equal(["no_execution_evidence", "kind_conversation_or_persona"], routines.Dropped.Select(item => item.Reason));

        // A stated method's review does not hinge on outcomeSupported; every other check still decides it.
        string Review(bool outcome, bool source = true) => JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(sourceFidelity: source, outcomeSupported: outcome),
            evidenceRefs = new[] { Source.ToString("D") },
            issues = Array.Empty<string>(),
            readRequests = Array.Empty<SkillLearningRead>()
        });
        Assert.False(SkillLearningContract.Review(Review(outcome: false), References).Approved);
        Assert.True(SkillLearningContract.Review(Review(outcome: false), References, stated: true).Approved);
        Assert.False(SkillLearningContract.Review(Review(outcome: false, source: false), References, stated: true).Approved);
        Assert.False(SkillLearningContract.Review(JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(outcomeSupported: false, reusableClass: false),
            evidenceRefs = new[] { Source.ToString("D") },
            issues = Array.Empty<string>(),
            readRequests = Array.Empty<SkillLearningRead>()
        }), References, stated: true).Approved);

        // A prose flag is judged as a method: role-play or writing is no longer excluded wholesale, facts still are.
        var state = new SkillLearningState([], [], 0, null, [], [], Flag: Dreaming("correction"), Note: "Keep the beat order.");
        var prose = SkillLearningWorker.DiscoveryInput(state, References);
        Assert.Contains("role-play, writing, research or planning can hold a skill", prose, StringComparison.Ordinal);
        Assert.DoesNotContain("casual conversation, greetings, role-play", prose, StringComparison.Ordinal);
        Assert.Contains("casual conversation, greetings, role-play",
            SkillLearningWorker.DiscoveryInput(state with { Flag = Dreaming("error_fix") }, References), StringComparison.Ordinal);
    }

    // Window signals (shared with the post-run pass): only an error then a fix triggers an evaluation by itself.
    [Fact]
    public void WindowSignalsTriggerOnlyOnAnErrorThenAFix()
    {
        SkillWindowSignal User(string text) => new("message", "user", null, text);
        SkillWindowSignal Tool(string name, string status, string text = "") => new("tool", name, status, text);
        Assert.Equal("no_tool_execution", SkillSignals.Trigger([User("Tell me about the sea."), new("message", "assistant", null, "")]));
        Assert.Equal("no_error_fix", SkillSignals.Trigger([User("Play Skull and Bones."), Tool("cloak_music", "succeeded"), Tool("cloak_music", "succeeded")]));
        Assert.Equal("no_tool_execution", SkillSignals.Trigger([User("Don't do that."), Tool("subagent_status", "succeeded")]));
        Assert.Null(SkillSignals.Trigger([Tool("playwright_page", "malformed_arguments"), Tool("playwright_page", "succeeded")]));
        Assert.Equal("no_error_fix", SkillSignals.Trigger([Tool("playwright_page", "succeeded"), Tool("playwright_page", "malformed_arguments")]));
        Assert.Equal("no_error_fix", SkillSignals.Trigger([Tool("exec", "failed"), Tool("file_edit", "succeeded")]));

        // A user message instructing a method marks a use as corrected (the post-run pass).
        Assert.True(SkillSignals.Instructs("No, use the bundled HTML instead."));
        Assert.False(SkillSignals.Instructs("Thanks, that looks right."));
        Assert.True(SkillSignals.AuditSampled(new Guid(0, 0, 0, [0, 0, 0, 0, 0, 0, 0, 20]), SkillSignals.AuditSampleRate));
        Assert.False(SkillSignals.AuditSampled(new Guid(0, 0, 0, [0, 0, 0, 0, 0, 0, 0, 21]), SkillSignals.AuditSampleRate));
        Assert.False(SkillSignals.AuditSampled(new Guid(0, 0, 0, [0, 0, 0, 0, 0, 0, 0, 20]), 0));
    }

    [Fact]
    public void RewordingNeedsSameWordsAndNoNewLiteral()
    {
        Assert.True(SkillLearningWorker.IsRewording("Play the song via cloak_music.", "Via cloak_music, play the song!"));
        Assert.True(SkillLearningWorker.IsRewording("Ask the user which song to play next.", "Ask the user which song they want to play next."));
        Assert.False(SkillLearningWorker.IsRewording("Run the syntax check.", "Run node --check src/main.mjs after the edit."));
        Assert.False(SkillLearningWorker.IsRewording("Start a local server.", "Start a local server on port 8944."));
        Assert.False(SkillLearningWorker.IsRewording("Wait for the page.", "Retry the request with exponential backoff when the server answers 429."));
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

    // Three supplied sources in frozen order, mirroring a production window whose UUIDs share a
    // prefix shape: the observed copy error cited d05d7025-... as 005d7025-....
    private static readonly SkillLearningEvidence[] Window =
    [
        new("005d8320-57d6-44af-a17f-007c88bd144a", "tool", "Built the archive.", true),
        new("d05d7025-7d85-4e9c-a31c-0b50f2ffcc91", "tool", "Validated archive members.", false),
        new("e76739ea-7d97-4ebe-9e5a-e9bdebfe0446", "message", "user_request: validate the archive", false)
    ];

    [Fact]
    public void EveryStageInputShowsHandlesInsteadOfSourceIdentifiers()
    {
        var references = new SkillLearningReferences(Window);
        Assert.Equal(["e1", "e2", "e3"], references.Evidence.Select(item => item.Ref));
        Assert.Equal(Window.Select(item => item with { Ref = "" }), references.Evidence.Select(item => item with { Ref = "" }));
        Assert.Equal(("e1 to e3", "e1"), (references.Valid, references.Fragments));
        var state = new SkillLearningState([], [], 0, null, [], [new("Inspect archive", [Window[2].Ref, Window[0].Ref], "Await readback")]);
        var input = SkillLearningWorker.DiscoveryInput(state, references);
        using (var parsed = JsonDocument.Parse(input))
        {
            Assert.Equal(["e3", "e1"], parsed.RootElement.GetProperty("unresolved")[0].GetProperty("EvidenceRefs").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal(["e1", "e2", "e3"], parsed.RootElement.GetProperty("evidence").EnumerateArray().Select(item => item.GetProperty("Ref").GetString()));
        }
        Assert.All(Window, item => Assert.DoesNotContain(item.Ref, input));
        Assert.Equal(["e2"], references.Project(new SkillRoutine("Validate", "Probe", [Window[1].Ref], "")).EvidenceRefs);
        // A stored identity outside the frozen window is a held invariant failure, never a guess.
        Assert.Equal(("invalid_response:provider_protocol", false), SkillLearningWorker.Classify(
            Assert.ThrowsAny<ProviderProtocolException>(() => references.Handles([Guid.NewGuid().ToString("D")])), "distill"));
        foreach (var function in new[] { SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction, SkillLearningContract.ReviewFunction })
        {
            var parameters = function.Parameters.GetProperty("properties");
            Assert.Contains("evidence[].Ref", parameters.GetProperty("readRequests").GetProperty("items").GetProperty("properties").GetProperty("sourceRef").GetProperty("description").GetString());
            Assert.DoesNotContain("UUID", parameters.GetRawText());
        }
        Assert.Contains("short handle in evidence[].Ref (e1, e2, ...)", SkillLearningContract.SystemPrompt);
        Assert.Contains("evidence handle as sourceRef", SkillLearningContract.SystemPrompt);
    }

    [Fact]
    public void HandleCitationsRoundTripToExactSourceIdentitiesInEveryStage()
    {
        var references = new SkillLearningReferences(Window);
        var discovery = SkillLearningContract.Discovery(DiscoveryJson(
            [new { operation = "Validate archive", avoidedDiscovery = "Unsafe members", evidenceRefs = new[] { "e2", "e1" }, unknowns = "", kind = "technique" }],
            [new { operation = "Inspect archive", evidenceRefs = new[] { "e3" }, missingEvidence = "Await readback" }]), references);
        Assert.Equal([Window[1].Ref, Window[0].Ref], Assert.Single(discovery.Routines).EvidenceRefs);
        Assert.Equal([Window[2].Ref], Assert.Single(discovery.Unresolved).EvidenceRefs);
        // Persisted state carries identities; the next stage shows the same handles again.
        var state = JsonSerializer.Deserialize<SkillLearningState>(JsonSerializer.Serialize(
            new SkillLearningState([], discovery.Routines, 0, null, [], discovery.Unresolved)))!;
        Assert.Equal(["e2", "e1"], references.Project(state.Routines[0]).EvidenceRefs);
        using (var input = JsonDocument.Parse(SkillLearningWorker.DiscoveryInput(state, references)))
            Assert.Equal("e3", input.RootElement.GetProperty("unresolved")[0].GetProperty("EvidenceRefs")[0].GetString());
        var candidate = SkillLearningWorker.ParseCandidate(JsonSerializer.Serialize(new
        {
            candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) },
            evidenceRefs = new[] { "e1", "e2" },
            readRequests = Array.Empty<object>()
        }, SkillContract.Json), references);
        Assert.Equal([Window[0].Ref, Window[1].Ref], candidate.Refs);
        var review = SkillLearningContract.Review(JsonSerializer.Serialize(new
        {
            checks = SkillContractTests.ReviewChecks(sourceFidelity: true, outcomeSupported: true, privacySafe: true, boundedApplicability: true),
            evidenceRefs = new[] { "e2" },
            issues = Array.Empty<string>(),
            readRequests = Array.Empty<object>()
        }), references);
        Assert.True(review.Approved);
        Assert.Equal([Window[1].Ref], review.Refs);
        var sources = Window.Select(item => new SkillLearningSource(item.Kind, Guid.Parse(item.Ref), DateTime.UtcNow, "hash", item.Fragment ? 20000 : 100)).ToArray();
        var expanded = SkillLearningContract.Expand("""{"readRequests":[{"sourceRef":"e1","offset":8192}]}""", new([.. sources], [], 0, null, [], []), references)!;
        Assert.Equal(new SkillLearningRead(Window[0].Ref, 8192), Assert.Single(expanded.Reads!));
    }

    [Fact]
    public void UnambiguousReferenceVariantsAreAcceptedAndReportedAsNotes()
    {
        var references = new SkillLearningReferences(Window);
        var corrections = new SkillLearningCorrections();
        var routine = Assert.Single(SkillLearningContract.Discovery(DiscoveryJson(
            [new { operation = "Validate archive", avoidedDiscovery = "Unsafe members", evidenceRefs = new[] { Window[1].Ref, "E3", " e1 ", "e2", Window[1].Ref.ToUpperInvariant() }, unknowns = "", kind = "technique" }], []),
            references, corrections).Routines);
        // Distinct identities in first-cited order; the repeated source is cited once.
        Assert.Equal([Window[1].Ref, Window[2].Ref, Window[0].Ref], routine.EvidenceRefs);
        Assert.Equal((2, 2, 2), (corrections.Identifiers, corrections.Spellings, corrections.Duplicates));
        var notes = corrections.Notes()!;
        Assert.Equal(3, notes.Length);
        Assert.Contains("cite the short handles from evidence[].Ref", notes[0]);
        Assert.Null(new SkillLearningCorrections().Notes());
        // Notes reach the model with the next correction of the same submission.
        var rejected = new SkillLearningResponseException(SkillLearningFailure.InvalidSchema, "x", reason: "string_too_long") { SchemaPath = "$.routines[0].operation" };
        using var feedback = JsonDocument.Parse(SkillLearningWorker.CorrectionFeedback("submit_skill_discovery", rejected, 2, references, corrections));
        Assert.Equal(notes, feedback.RootElement.GetProperty("notes").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal("e1 to e3", feedback.RootElement.GetProperty("validEvidenceRefs").GetString());
        // A source UUID also resolves as a read request, persisting the canonical identity.
        var sources = Window.Select(item => new SkillLearningSource(item.Kind, Guid.Parse(item.Ref), DateTime.UtcNow, "hash", 20000)).ToArray();
        var reads = new SkillLearningCorrections();
        var expanded = SkillLearningContract.Expand(JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef = Window[0].Ref.ToUpperInvariant(), offset = 8192 } } }),
            new([.. sources], [], 0, null, [], []), references, reads)!;
        Assert.Equal(new SkillLearningRead(Window[0].Ref, 8192), Assert.Single(expanded.Reads!));
        Assert.Equal(1, reads.Identifiers);
    }

    [Fact]
    public void UnknownReferencesAreNeverGuessedAndCorrectionsNameValidHandles()
    {
        var references = new SkillLearningReferences(Window);
        string[] invalid = ["005d7025-7d85-4e9c-a31c-0b50f2ffcc91", "e4", "e0", "1", "evidence e1", "", "{d05d7025-7d85-4e9c-a31c-0b50f2ffcc91}", "e01", "s1", "e2e"];
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(DiscoveryJson(
            [new { operation = "Validate archive", avoidedDiscovery = "Unsafe members", evidenceRefs = invalid.Prepend("e1").ToArray(), unknowns = "", kind = "technique" }], []), references));
        Assert.Equal("invalid_response:invalid_evidence; stage=discovery; path=$.routines[0].evidenceRefs[1]; reason=unknown_reference", failure.Diagnostic("discovery"));
        Assert.Equal(Enumerable.Range(1, SkillLearningContract.MaxListedReferenceViolations).Select(index => new SkillLearningViolation($"$.routines[0].evidenceRefs[{index}]", "unknown_reference")),
            failure.Violations);
        Assert.Contains("(e1 to e3)", failure.Message);
        var feedback = SkillLearningWorker.CorrectionFeedback("submit_skill_discovery", failure, 0, references);
        using (var parsed = JsonDocument.Parse(feedback))
        {
            Assert.Equal("unknown_reference", parsed.RootElement.GetProperty("reasonCode").GetString());
            Assert.Equal("e1 to e3", parsed.RootElement.GetProperty("validEvidenceRefs").GetString());
            Assert.False(parsed.RootElement.TryGetProperty("notes", out _));
        }
        Assert.All(invalid.Where(value => value.Length > 2), value => Assert.DoesNotContain(value, feedback));
        // Review and distillation apply the same contract.
        Assert.Equal("invalid_response:invalid_evidence; stage=review; path=$.evidenceRefs[0]; reason=unknown_reference", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningContract.Review(JsonSerializer.Serialize(new
            {
                checks = SkillContractTests.ReviewChecks(sourceFidelity: true, outcomeSupported: true, privacySafe: true, boundedApplicability: true),
                evidenceRefs = new[] { invalid[0] },
                issues = Array.Empty<string>(),
                readRequests = Array.Empty<object>()
            }), references)).Diagnostic("review"));
        Assert.Equal("invalid_response:invalid_evidence; stage=distill; path=$.evidenceRefs[1]; reason=unknown_reference", Assert.Throws<SkillLearningResponseException>(() =>
            SkillLearningWorker.ParseCandidate(JsonSerializer.Serialize(new
            {
                candidates = new[] { SkillContractTests.Candidate(SkillContractTests.Example) },
                evidenceRefs = new[] { "e1", "e9" },
                readRequests = Array.Empty<object>()
            }), references)).Diagnostic("distill"));
    }

    [Theory]
    [InlineData("e9", 8192, "$.readRequests[0].sourceRef", "unknown_read_source", "(e1)")]
    [InlineData("005d7025-7d85-4e9c-a31c-0b50f2ffcc91", 8192, "$.readRequests[0].sourceRef", "unknown_read_source", "(e1)")]
    [InlineData("e2", 8192, "$.readRequests[0].offset", "read_offset_out_of_range", "e2 was supplied completely")]
    [InlineData("e1", 8191, "$.readRequests[0].offset", "read_offset_out_of_range", "from 8192 to 19999")]
    [InlineData("e1", 20000, "$.readRequests[0].offset", "read_offset_out_of_range", "from 8192 to 19999")]
    [InlineData("e1", 16384, "$.readRequests[0]", "duplicate_read", "e1 at offset 16384 was already supplied")]
    public void ReadRequestFailuresNameTheFieldAndTheValidHandles(string sourceRef, int offset, string path, string reason, string guidance)
    {
        var references = new SkillLearningReferences(Window);
        SkillLearningSource[] sources = [new("tool", Guid.Parse(Window[0].Ref), DateTime.UtcNow, "hash", 20000),
            new("tool", Guid.Parse(Window[1].Ref), DateTime.UtcNow, "hash", 100), new("message", Guid.Parse(Window[2].Ref), DateTime.UtcNow, "hash", 40)];
        var state = new SkillLearningState(sources, [], 0, null, [], [], Reads: [new(Window[0].Ref, 16384)], ReadExpansions: 1);
        var failure = Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Expand(
            JsonSerializer.Serialize(new { readRequests = new[] { new { sourceRef, offset } } }), state, references));
        Assert.Equal($"invalid_response:invalid_evidence; stage=review; path={path}; reason={reason}", failure.Diagnostic("review"));
        Assert.Contains(guidance, failure.Message);
        Assert.DoesNotContain("005d7025", failure.Message);
    }

    [Fact]
    public void MissingReadRequestsMeansNoReadsAndIsReportedOtherOmissionsStayErrors()
    {
        const string withoutReads = """{"routines":[],"unresolved":[],"capacityExceeded":false}""";
        var corrections = new SkillLearningCorrections();
        var defaulted = SkillLearningCorrections.DefaultReadRequests(withoutReads, corrections);
        Assert.True(corrections.OmittedReads);
        var (routines, unresolved) = SkillLearningContract.Discovery(defaulted, References, corrections);
        Assert.Empty(routines); Assert.Empty(unresolved);
        Assert.Contains(corrections.Notes()!, note => note.Contains("missing readRequests as []", StringComparison.Ordinal));

        foreach (var unchanged in new[] { """{"readRequests":[],"routines":[]}""", "[]", "not json" })
        {
            var untouched = new SkillLearningCorrections();
            Assert.Equal(unchanged, SkillLearningCorrections.DefaultReadRequests(unchanged, untouched));
            Assert.False(untouched.Any);
        }
        // Other required fields are never invented.
        var missingFlag = SkillLearningCorrections.DefaultReadRequests("""{"routines":[],"unresolved":[]}""", new SkillLearningCorrections());
        Assert.Equal("invalid_response:invalid_schema",
            Assert.Throws<SkillLearningResponseException>(() => SkillLearningContract.Discovery(missingFlag, References)).Category);
    }
}
