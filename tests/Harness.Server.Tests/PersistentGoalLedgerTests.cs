using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PersistentGoalLedgerTests
{
    private static readonly IReadOnlySet<string> Evidence = new HashSet<string> { "e1" };
    private static PersistentGoalState Empty => new(0, 1, null, "No work selected.", []);
    private static Dictionary<string, object?> Op(string name, params (string Key, object? Value)[] fields)
    {
        var result = new Dictionary<string, object?> { ["op"] = name, ["reason"] = "Observed user intent.", ["evidenceRefs"] = new[] { "e1" } };
        foreach (var (key, value) in fields) result.Add(key, value);
        return result;
    }
    private static Dictionary<string, object?> Add(string name, string outcome, string state = "active", string? parent = null) =>
        Op("add_goal", ("newRef", "new:" + name), ("outcome", outcome), ("state", state),
            ("parentRef", parent), ("origin", "user_explicit"));
    private static PersistentGoalState Apply(PersistentGoalState state, params Dictionary<string, object?>[] ops) =>
        PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new { decision = "apply", operations = ops }), state, Evidence);

    [Fact]
    public void EmptySubmissionIsRejectedByBothTheProviderSchemaAndCoreReceipt()
    {
        var schema = PersistentGoalLedgerContract.SubmissionFunction.Parameters;
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "decision" }, schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "apply", "need_context", "capacity_exceeded" }, schema.GetProperty("properties")
            .GetProperty("decision").GetProperty("enum").EnumerateArray().Select(item => item.GetString()));
        var error = Assert.Throws<GoalLedgerUnavailableException>(() =>
            PersistentGoalLedgerContract.Apply("{}", Empty, Evidence));
        Assert.True(error.ProposalRejected);
        Assert.Equal("Missing required 'decision'. Use \"decision\":\"apply\" with operations, \"need_context\" with requests, or \"capacity_exceeded\" with reason.", error.Message);
    }

    // Qwen-style XML tool calls carry each argument as text; TensorFold decodes it to
    // JSON only from a single top-level type. Named private calls are not grammar
    // constrained, so a union-typed parameter would reach Core as a raw string.
    [Fact]
    public void GoalObserverFunctionParametersEachDeclareOneTopLevelJsonType()
    {
        foreach (var function in new[] { PersistentGoalLedgerContract.SubmissionFunction, GoalProgressSummary.Function })
            foreach (var parameter in function.Parameters.GetProperty("properties").EnumerateObject())
                Assert.True(parameter.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String,
                    $"{function.Name}.{parameter.Name} needs one top-level type");
    }

    [Fact]
    public void UnambiguousMissingDecisionIsInferredAndReportedWhenTheBatchIsStillRejected()
    {
        var applied = PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new { operations = new[] { Add("a", "Ship it") } }),
            Empty, Evidence);
        Assert.Equal("Ship it", Assert.Single(applied.Goals).Outcome);

        var context = Assert.Throws<PersistentGoalContextRequestException>(() => PersistentGoalLedgerContract.Apply(
            "{\"requests\":{\"goalRefs\":[\"g1\"]}}", applied, Evidence));
        Assert.Equal(new[] { "g1" }, context.Refs);

        var rejected = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { operations = new[] { Op("set_state", ("goalRef", "g9"), ("state", "paused")) } }),
            applied, Evidence));
        Assert.True(rejected.ProposalRejected);
        Assert.EndsWith("(Core read the missing decision as apply because only operations were supplied; include \"decision\":\"apply\".)", rejected.Message);

        foreach (var ambiguous in new[] { "{\"reason\":\"PRIVATE\"}", "{\"operations\":[],\"requests\":{\"query\":\"x\"}}", "{\"operations\":[],\"reason\":\"PRIVATE\"}" })
        {
            var error = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(ambiguous, applied, Evidence));
            Assert.StartsWith("Missing required 'decision'.", error.Message);
            Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
        }
    }

    // Live TensorFold probe (2026-10-10): the unconstrained named call filled every root
    // parameter and combined independent mistakes. decision stays the discriminator, and
    // one correction receives every structural/reference problem in the batch.
    [Fact]
    public void InertSiblingPayloadsAreIgnoredAndIndependentProblemsAreReportedTogether()
    {
        var state = Apply(Empty, Add("a", "Finish export"), Op("add_detail", ("newRef", "new:d"), ("goalRef", "new:a"),
            ("kind", "progress"), ("text", "Serializer implemented")));
        var requests = new { detailRefs = new[] { "d2" }, goalRefs = new[] { "g1" }, query = "PRIVATE_QUERY" };
        var applied = PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new[] { Op("set_state", ("goalRef", "g1"), ("state", "satisfied")) },
            requests,
            reason = "PRIVATE_REASON"
        }), state, Evidence);
        Assert.Equal("satisfied", Assert.Single(applied.Goals).State);

        var missingReason = Op("revise_detail", ("detailRef", "d2"), ("text", "Verified by tests"));
        missingReason.Remove("reason");
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new[]
            {
                Op("set_state", ("goalRef", "g1"), ("state", "satisfied")),
                missingReason,
                Add("next", "Add CSV import", parent: "new:export"),
                Op("set_focus", ("goalRef", "d2"), ("explanation", "PRIVATE_EXPLANATION"))
            },
            requests
        }), state, Evidence));
        Assert.True(error.ProposalRejected);
        Assert.StartsWith("Goal delta has 3 invalid operation fields; none was applied. Correct all of them: ", error.Message);
        Assert.Contains("$.operations[1]: Goal delta $.operations.revise_detail: missing required property 'reason'.", error.Message);
        Assert.Contains("$.operations[2]: Unknown or incorrectly typed parentRef. 'new:export' is not defined by an add_goal newRef in this batch.", error.Message);
        Assert.Contains("$.operations[3]: Unknown or incorrectly typed goalRef. 'd2' identifies a detail", error.Message);
        Assert.EndsWith("(Core ignored 'requests' because decision=apply uses only operations; omit unused decision payloads.)", error.Message);
        Assert.InRange(error.Message.Length, 1, 1000);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);

        var many = Enumerable.Range(0, 64).Select(i => Op("set_state", ("goalRef", "g" + (100 + i)), ("state", "paused"))).ToArray();
        var bounded = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state, many));
        Assert.StartsWith("Goal delta has 64 invalid operation fields", bounded.Message);
        Assert.Contains("more; recheck every operation against the schema.", bounded.Message);
        Assert.InRange(bounded.Message.Length, 1, 1000);
    }

    [Theory]
    [InlineData("revise_detail", "detailRef", "g1", "'g1' identifies a goal, but this field needs a detail")]
    [InlineData("set_state", "goalRef", "d2", "'d2' identifies a detail, but this field needs a goal")]
    [InlineData("set_state", "goalRef", "g57", "'g57' is not in the supplied ledger view")]
    [InlineData("revise_detail", "detailRef", "d57", "submit decision=need_context with requests.detailRefs first")]
    [InlineData("set_state", "goalRef", "new:missing", "'new:missing' is not defined by an add_goal newRef in this batch")]
    [InlineData("set_state", "goalRef", "PRIVATE_TEXT", "never a UUID, outcome text or other value")]
    [InlineData("set_state", "goalRef", "7d4c1a8e-6a7e-4d4c-9d34-0b5bcb1f3f11", "never a UUID, outcome text or other value")]
    public void ReferenceFeedbackNamesOnlyAliasShapedValuesAndTheExactRepair(string op, string field, string value, string expected)
    {
        var state = Apply(Empty, Add("a", "A"), Op("add_detail", ("newRef", "new:d"), ("goalRef", "new:a"),
            ("kind", "progress"), ("text", "Observed")));
        var fields = op == "set_state" ? new[] { (field, (object?)value), ("state", "paused") } : [(field, value), ("text", "Updated")];
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state, Op(op, fields)));
        Assert.StartsWith($"$.operations[0]: Unknown or incorrectly typed {field}.", error.Message);
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("7d4c1a8e", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NearMissPropertyNamesTheCanonicalFieldWithoutEchoingTheKey()
    {
        var op = Add("a", "A");
        op["evidence_refs"] = op["evidenceRefs"];
        op.Remove("evidenceRefs");
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "apply", operations = new[] { op } }), Empty, Evidence));
        Assert.Contains("list under a misspelled property name (use exactly 'evidenceRefs'): [0]", error.Message);
        Assert.DoesNotContain("evidence_refs", error.Message, StringComparison.Ordinal);
        op.Remove("evidence_refs");
        op["evidenceRefs"] = new[] { "e1" };
        op["Outcomes"] = "PRIVATE";
        error = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "apply", operations = new[] { op } }), Empty, Evidence));
        Assert.Contains("unknown property. A property name differs from 'outcome' only by case, separators or plural; use exactly 'outcome'. Allowed here: newRef, parentRef, outcome, state, origin, op, reason, evidenceRefs.", error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EvidenceFeedbackCoversWholeBatchWithinCorrectionBudgetWithoutPrivateValues()
    {
        var ops = Enumerable.Range(0, 64).Select(i => Add("g" + i, "Outcome")).ToArray();
        for (var i = 0; i < ops.Length; i++)
            ops[i]["evidenceRefs"] = (i % 3) switch
            {
                0 => new[] { "d117", "e1" },
                1 => new[] { "PRIVATE_UNAVAILABLE_REFERENCE" },
                _ => Array.Empty<string>()
            };
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, ops));
        Assert.True(error.ProposalRejected);
        Assert.Contains("ledger aliases used as evidence: [0,3,6", error.Message);
        Assert.Contains("unavailable event references: [1,4,7", error.Message);
        Assert.Contains("missing/empty/malformed list: [2,5,8", error.Message);
        Assert.Contains("63]", error.Message);
        Assert.Contains("requests.detailRefs", error.Message);
        Assert.Contains("Repair ALL", error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message);
        Assert.True(error.Message.Length <= 1000, error.Message);
        var correction = GoalLedgerObserver.CreateCorrectionPrompt([], "{}", error.Message);
        Assert.Contains(error.Message, correction[0].Content);
        Assert.Empty(Empty.Goals);
    }

    [Fact]
    public void MalformedEvidenceListsAreReportedTogetherWithoutThrowingParserErrors()
    {
        var ops = Enumerable.Range(0, 6).Select(i => Add("g" + i, "Outcome")).ToArray();
        ops[0].Remove("evidenceRefs");
        ops[1]["evidenceRefs"] = "PRIVATE";
        ops[2]["evidenceRefs"] = new object?[] { null };
        ops[3]["evidenceRefs"] = new[] { "e1", "e1" };
        ops[4]["evidenceRefs"] = new[] { " padded " };
        ops[5]["evidenceRefs"] = Enumerable.Repeat("e1", 33).ToArray();
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, ops));
        Assert.Contains("missing/empty/malformed list: [0,1,2,3,4,5]", error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message);
        Assert.True(error.ProposalRejected);
    }

    [Fact]
    public void CorrectingOnlyFirstAliasStillReportsEveryRemainingInvalidOperation()
    {
        var ops = Enumerable.Range(0, 4).Select(i => Add("g" + i, "Outcome")).ToArray();
        foreach (var op in ops) op["evidenceRefs"] = new[] { "d117" };
        ops[0]["evidenceRefs"] = new[] { "e1" };
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, ops));
        Assert.Contains("ledger aliases used as evidence: [1,2,3]", error.Message);
        foreach (var op in ops) op["evidenceRefs"] = new[] { "e1" };
        Assert.Equal(4, Apply(Empty, ops).Goals.Count);
    }

    [Theory]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public void DetailTextLimitCountsUnicodeCharactersAndPreservesAtomicity(int length, bool accepted)
    {
        var state = Apply(Empty, Add("a", "A"));
        var text = string.Concat(Enumerable.Repeat("🚀", length));
        var add = Op("add_detail", ("newRef", "new:progress"), ("goalRef", "g1"),
            ("kind", "progress"), ("text", text));
        if (accepted)
        {
            var result = Apply(state, add);
            Assert.Equal(text, Assert.Single(Assert.Single(result.Goals).Details).Text);
            Assert.Equal(text, Assert.Single(Assert.Single(Apply(result,
                Op("revise_detail", ("detailRef", "d2"), ("text", text))).Goals).Details).Text);
        }
        else
        {
            var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state, add));
            Assert.Contains("$.operations[0]", error.Message);
            Assert.Contains("1025 Unicode characters; maximum 1024", error.Message);
            Assert.True(error.ProposalRejected);
            Assert.Equal(new GoalLedgerTextLengthViolation("$.operations[0].add_detail.text", 1025, 1024, 600), error.TextLengthViolation);
            var withDetail = Apply(state, Op("add_detail", ("newRef", "new:d"), ("goalRef", "g1"),
                ("kind", "progress"), ("text", "Original")));
            var revisionError = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(withDetail,
                Op("revise_detail", ("detailRef", "d2"), ("text", text))));
            Assert.Contains("maximum 1024", revisionError.Message);
            Assert.Equal(new GoalLedgerTextLengthViolation("$.operations[0].revise_detail.text", 1025, 1024, 600), revisionError.TextLengthViolation);
            Assert.Equal("Original", Assert.Single(Assert.Single(withDetail.Goals).Details).Text);
        }
        Assert.Empty(Assert.Single(state.Goals).Details);
    }

    [Fact]
    public void OversizedOutcomeHasStructuredRewriteGuidanceWithoutEchoingContent()
    {
        var text = new string('x', 501);
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, Add("a", text)));
        Assert.Equal(new GoalLedgerTextLengthViolation("$.operations[0].add_goal.outcome", 501, 500, 333), error.TextLengthViolation);
        Assert.DoesNotContain(text, error.Message);
        Assert.Empty(Empty.Goals);
    }

    [Fact]
    public void EveryOversizedFieldIsReportedTogetherWithoutPartialApplication()
    {
        var state = Apply(Empty, Add("a", "A"));
        var originalRevision = state.Revision;
        var oversized = string.Concat(Enumerable.Repeat("🚀", 1025));
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("add_detail", ("newRef", "new:first"), ("goalRef", "g1"),
                ("kind", "progress"), ("text", oversized)),
            Op("add_detail", ("newRef", "new:second"), ("goalRef", "g1"),
                ("kind", "progress"), ("text", oversized))));

        Assert.Null(error.TextLengthViolation);
        Assert.Equal([
            "$.operations[0].add_detail.text",
            "$.operations[1].add_detail.text"
        ], error.TextLengthViolations.Select(violation => violation.Path));
        Assert.All(error.TextLengthViolations, violation =>
            Assert.Equal((1025, 1024, 600),
                (violation.ActualCharacters, violation.MaximumCharacters, violation.RewriteTargetCharacters)));
        Assert.Contains("2 text fields", error.Message);
        Assert.Equal(originalRevision, state.Revision);
        Assert.Empty(Assert.Single(state.Goals).Details);
    }

    [Theory]
    [InlineData(null, "must be a JSON string")]
    [InlineData("", "must contain non-whitespace")]
    [InlineData(" x", "leading or trailing whitespace")]
    [InlineData("x\0y", "NUL character")]
    public void DetailTextFailuresExplainRepairWithoutEchoingContent(string? text, string expected)
    {
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Add("a", "A"), Op("add_detail", ("newRef", "new:d"), ("goalRef", "new:a"),
                ("kind", "progress"), ("text", text))));
        Assert.Contains("$.operations[1].add_detail", error.Message);
        Assert.Contains(expected, error.Message);
        Assert.True(error.ProposalRejected);
    }

    [Fact]
    public void SubmissionSchemaUsesDetailLimitWithoutExpandingOtherTextFields()
    {
        using var schema = JsonDocument.Parse(PersistentGoalLedgerContract.SubmissionFunction.Parameters.GetRawText());
        var variants = schema.RootElement.GetProperty("properties")
            .GetProperty("operations").GetProperty("items").GetProperty("anyOf");
        foreach (var variant in variants.EnumerateArray())
        {
            var properties = variant.GetProperty("properties");
            Assert.Contains("1 to 500 Unicode characters", properties.GetProperty("reason").GetProperty("description").GetString());
            if (properties.TryGetProperty("text", out var text))
                Assert.Contains("1 to 1024 Unicode characters", text.GetProperty("description").GetString());
        }
    }

    [Fact]
    public void InvalidJsonRetainsFailureClassificationWithoutPrivateParserDetails()
    {
        var error = Assert.Throws<GoalLedgerUnavailableException>(() =>
            PersistentGoalLedgerContract.Apply("{\"PRIVATE_KEY\":PRIVATE_VALUE}", Empty, Evidence));
        Assert.Equal("Goal-ledger provider returned invalid JSON.", error.Message);
        Assert.True(error.ProposalRejected);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("{\"decision\":\"apply\",\"operations\":\"PRIVATE_VALUE\"}", "Goal delta operations must be an array.")]
    [InlineData("{\"decision\":\"apply\"}", "Goal delta $: missing required property 'operations'.")]
    [InlineData("{\"decision\":\"apply\",\"operations\":[],\"query\":\"PRIVATE_VALUE\"}", "Goal delta $: unexpected schema property 'query'. Allowed here: decision, operations, requests, reason.")]
    [InlineData("{\"decision\":\"apply\",\"operations\":[],\"PRIVATE_KEY\":\"PRIVATE_VALUE\"}", "Goal delta $: unknown property. Allowed here: decision, operations, requests, reason.")]
    [InlineData("{\"decision\":\"capacity_exceeded\",\"reason\":\"PRIVATE_VALUE\",\"operations\":[]}", "Goal delta $: unexpected schema property 'operations'. Allowed here: decision, reason.")]
    [InlineData("{\"decision\":\"need_context\",\"requests\":{\"operations\":[]}}", "Goal delta $.requests: unexpected schema property 'operations'. Allowed here: goalRefs, detailRefs, evidenceRefs, query.")]
    [InlineData("{\"decision\":\"need_context\",\"requests\":{\"PRIVATE_KEY\":\"PRIVATE_VALUE\"}}", "Goal delta $.requests: unknown property. Allowed here: goalRefs, detailRefs, evidenceRefs, query.")]
    [InlineData("{\"decision\":\"need_context\",\"requests\":null}", "Goal delta $.requests: expected an object.")]
    [InlineData("{\"decision\":\"apply\",\"operations\":[{\"op\":\"set_focus\",\"goalRef\":null,\"explanation\":\"PRIVATE_VALUE\",\"evidenceRefs\":[\"e1\"]}]}", "$.operations[0]: Goal delta $.operations.set_focus: missing required property 'reason'.")]
    [InlineData("{\"decision\":\"apply\",\"operations\":[{\"op\":\"set_focus\",\"goalRef\":null,\"explanation\":\"PRIVATE_VALUE\",\"reason\":\"PRIVATE_REASON\",\"evidenceRefs\":[\"e1\"],\"state\":\"active\"}]}", "$.operations[0]: Goal delta $.operations.set_focus: unexpected schema property 'state'. Allowed here: goalRef, explanation, op, reason, evidenceRefs.")]
    public void ShapeDiagnosticsUseOnlySchemaOwnedContextAndNeverResponseContent(string json, string expected)
    {
        var error = Assert.Throws<GoalLedgerUnavailableException>(() =>
            PersistentGoalLedgerContract.Apply(json, Empty, Evidence));
        Assert.Equal(expected, error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("constraint")]
    [InlineData("acceptance")]
    [InlineData("progress")]
    [InlineData("blocker")]
    [InlineData("question")]
    public void NonDependencyNullRelationMeansNoRelationshipButNonNullIsRejected(string kind)
    {
        var state = Apply(Empty, Add("a", "A"),
            Op("add_detail", ("newRef", "new:detail"), ("goalRef", "new:a"),
                ("kind", kind), ("text", "Observed detail"), ("relatedGoalRef", null)));
        var updated = Apply(state, Op("revise_detail", ("detailRef", "d2"),
            ("text", "Updated detail"), ("relatedGoalRef", null)));
        Assert.Null(Assert.Single(Assert.Single(updated.Goals).Details).RelatedGoalId);
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("revise_detail", ("detailRef", "d2"), ("text", "Bad relation"), ("relatedGoalRef", "g1"))));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, Add("a", "A"),
            Op("add_detail", ("newRef", "new:detail"), ("goalRef", "new:a"),
                ("kind", kind), ("text", "Bad relation"), ("relatedGoalRef", "new:a"))));
    }

    [Theory]
    [InlineData("apply", "operations")]
    [InlineData("need_context", "requests")]
    [InlineData("capacity_exceeded", "reason")]
    public void ProviderSchemaKeepsTheDecisionDiscriminatorShallow(string decision, string payload)
    {
        var root = PersistentGoalLedgerContract.SubmissionFunction.Parameters;
        Assert.False(root.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "decision" }, root.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(new[] { "apply", "need_context", "capacity_exceeded" }, root.GetProperty("properties")
            .GetProperty("decision").GetProperty("enum").EnumerateArray().Select(x => x.GetString()));
        Assert.False(root.TryGetProperty("anyOf", out _));
        Assert.True(root.GetProperty("properties").TryGetProperty(payload, out var field));
        Assert.Contains(decision, field.GetProperty("description").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ContextRequestAlternativesRequireEvidenceOrBoundedQueryGuidance()
    {
        var alternatives = PersistentGoalLedgerContract.SubmissionFunction.Parameters.GetProperty("properties")
            .GetProperty("requests").GetProperty("anyOf");
        Assert.Equal(4, alternatives.GetArrayLength());
        foreach (var branch in alternatives.EnumerateArray())
        {
            Assert.False(branch.GetProperty("additionalProperties").GetBoolean());
            var field = Assert.Single(branch.GetProperty("required").EnumerateArray()).GetString()!;
            var property = branch.GetProperty("properties").GetProperty(field);
            if (field == "query")
            {
                Assert.Contains("1 to 1024", property.GetProperty("description").GetString());
                Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
                    "{\"decision\":\"need_context\",\"requests\":{\"query\":\"\"}}", Empty, Evidence));
            }
            else Assert.Equal(1, property.GetProperty("minItems").GetInt32());
        }
    }

    [Fact]
    public void DependencyOmissionPreservesRelationAndExplicitNullClearsIt()
    {
        var state = Apply(Empty, Add("a", "A"), Add("b", "B"),
            Op("add_detail", ("newRef", "new:dependency"), ("goalRef", "new:b"),
                ("kind", "dependency"), ("text", "Wait for A"), ("relatedGoalRef", "new:a")));
        var preserved = Apply(state, Op("revise_detail", ("detailRef", "d3"), ("text", "Still waiting")));
        Assert.Equal(state.Goals[0].Id, Assert.Single(preserved.Goals[1].Details).RelatedGoalId);
        var cleared = Apply(preserved, Op("revise_detail", ("detailRef", "d3"),
            ("text", "External prerequisite"), ("relatedGoalRef", null)));
        Assert.Null(Assert.Single(cleared.Goals[1].Details).RelatedGoalId);
    }

    [Fact]
    public void RecordedQwenFunctionSubmissionAppliesGoalConstraintAndFocus()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "goal-function-qwen.json"));
        var state = PersistentGoalLedgerContract.Apply(json, Empty,
            new HashSet<string> { "cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90" });
        var goal = Assert.Single(state.Goals);
        Assert.Equal("active", goal.State);
        Assert.Equal("Produce and approve the ORBIT release checklist", goal.Outcome);
        Assert.Equal(goal.Id, state.FocusGoalId);
        var constraint = Assert.Single(goal.Details);
        Assert.Equal("constraint", constraint.Kind);
        Assert.Equal("Keep all artifacts local", constraint.Text);
        Assert.Contains(constraint.Id, goal.ConstraintRefs);
    }

    [Fact]
    public void ForwardReferencesAllocateStableIdentitiesAndOmissionPreservesOtherGoals()
    {
        var state = Apply(Empty, Add("child", "Implement", parent: "new:parent"), Add("parent", "Ship"),
            Op("set_focus", ("goalRef", "new:child"), ("explanation", "Implement first.")));
        Assert.Equal(2, state.Goals.Count);
        var child = Assert.Single(state.Goals, g => g.Outcome == "Implement");
        var parent = Assert.Single(state.Goals, g => g.Outcome == "Ship");
        Assert.Equal(parent.Id, child.ParentId);
        Assert.Equal(child.Id, state.FocusGoalId);
        var updated = Apply(state, Op("revise_goal", ("goalRef", "g1"), ("outcome", "Implement and verify")));
        Assert.Equal(child.Id, Assert.Single(updated.Goals, g => g.Alias == 1).Id);
        Assert.Equal(parent, Assert.Single(updated.Goals, g => g.Alias == 2));
        Assert.Equal("Implement", child.Outcome);
        Assert.Equal(2, updated.Revision);
    }

    [Fact]
    public void EmptyAndSemanticNoOpPreserveExactStateAndRevision()
    {
        var state = Apply(Empty, Add("a", "Keep 001.20 and /Path/Case"));
        Assert.Same(state, Apply(state));
        Assert.Same(state, Apply(state, Op("revise_goal", ("goalRef", "g1"), ("outcome", "Keep 001.20 and /Path/Case"))));
        Assert.Same(state, Apply(state, Op("set_state", ("goalRef", "g1"), ("state", "active"))));
    }

    [Fact]
    public void ParentPauseCascadesButExplicitContradictionRejectsAtomically()
    {
        var state = Apply(Empty, Add("p", "Parent"), Add("c", "Child", parent: "new:p"));
        var paused = Apply(state, Op("set_state", ("goalRef", "g1"), ("state", "paused")));
        Assert.All(paused.Goals, g => Assert.Equal("paused", g.State));
        Assert.All(state.Goals, g => Assert.Equal("active", g.State));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("set_state", ("goalRef", "g1"), ("state", "paused")),
            Op("set_state", ("goalRef", "g2"), ("state", "active"))));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("set_state", ("goalRef", "g1"), ("state", "satisfied"))));
        var complete = Apply(state,
            Op("set_state", ("goalRef", "g1"), ("state", "satisfied")),
            Op("set_state", ("goalRef", "g2"), ("state", "satisfied")));
        Assert.All(complete.Goals, g => Assert.Equal("satisfied", g.State));
    }

    [Fact]
    public void MovingChildOutBeforeParentCancellationPreservesItAndInheritedConstraintIdentity()
    {
        var state = Apply(Empty, Add("p", "Parent"), Add("c", "Child", parent: "new:p"),
            Op("add_detail", ("newRef", "new:restriction"), ("goalRef", "new:p"), ("kind", "constraint"), ("text", "No deployment.")));
        var restriction = Assert.Single(Assert.Single(state.Goals, g => g.Alias == 1).Details);
        var moved = Apply(state,
            Op("set_state", ("goalRef", "g1"), ("state", "cancelled")),
            Op("move_goal", ("goalRef", "g2"), ("parentRef", null)));
        var child = Assert.Single(moved.Goals, g => g.Alias == 2);
        Assert.Null(child.ParentId);
        Assert.Equal("active", child.State);
        Assert.Equal(restriction.Id, Assert.Single(child.ConstraintRefs));
        var revised = Apply(moved, Op("revise_detail", ("detailRef", "d3"), ("text", "Deployment allowed after approval.")));
        Assert.Equal(restriction.Id, Assert.Single(Assert.Single(revised.Goals, g => g.Alias == 2).ConstraintRefs));
    }

    [Fact]
    public void CombinedHierarchyDependencyCycleIsRejected()
    {
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Add("p", "Parent"), Add("c", "Child", parent: "new:p"), Add("r", "Other root"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:c"), ("kind", "dependency"),
                ("text", "Wait for root."), ("relatedGoalRef", "new:r")),
            Op("add_detail", ("newRef", "new:loop"), ("goalRef", "new:r"), ("kind", "dependency"),
                ("text", "Wait for parent."), ("relatedGoalRef", "new:p"))));
    }

    [Fact]
    public void CancelledPredecessorDoesNotSatisfyFocusPrerequisite()
    {
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Add("a", "First", "cancelled"), Add("b", "Second"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:b"), ("kind", "dependency"),
                ("text", "First must finish."), ("relatedGoalRef", "new:a")),
            Op("set_focus", ("goalRef", "new:b"), ("explanation", "Work now."))));
    }

    [Theory]
    [InlineData("active", false, "not satisfied")]
    [InlineData("paused", false, "not satisfied")]
    [InlineData("cancelled", false, "not satisfied")]
    [InlineData("satisfied", true, "pending evidence support")]
    public void FocusDiagnosticsIdentifyUnresolvedPrerequisiteWithoutLeakingContent(string lifecycle, bool pending, string reason)
    {
        var state = Apply(Empty, Add("a", "PRIVATE_PREREQUISITE", lifecycle), Add("b", "PRIVATE_FOCUS"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:b"), ("kind", "dependency"),
                ("text", "PRIVATE_DEPENDENCY"), ("relatedGoalRef", "new:a")));
        state = state with { Goals = state.Goals.Select(goal => goal.Alias == 1 ? goal with { SupportPending = pending } : goal).ToArray() };
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("set_focus", ("goalRef", "g2"), ("explanation", "PRIVATE_EXPLANATION"))));
        Assert.Equal($"Primary focus g2 has unresolved prerequisite d3 on g1 ({reason}).", error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
        Assert.Null(state.FocusGoalId);
    }

    [Fact]
    public void FocusDiagnosticsDistinguishPendingSupportFromInactiveLifecycle()
    {
        var state = Apply(Empty, Add("a", "PRIVATE_GOAL"));
        var pending = state with { Goals = [state.Goals[0] with { SupportPending = true }] };
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(pending,
            Op("set_focus", ("goalRef", "g1"), ("explanation", "PRIVATE_REASON"))));
        Assert.Equal("Primary focus g1 has pending evidence support. In the same batch, review it (revise_goal plus set_state for a pending goal; revise_detail or retract_detail for each pending detail or inherited constraint), or focus another eligible goal or goalRef=null.", error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
        Assert.True(pending.Goals[0].SupportPending);
        Assert.Null(pending.FocusGoalId);
    }

    [Theory]
    [InlineData("active", false)]
    [InlineData("cancelled", false)]
    [InlineData("satisfied", true)]
    public void ExplicitSatisfactionRequiresSupportedSatisfiedDependencies(string predecessorState, bool pending)
    {
        var state = Apply(Empty, Add("a", "First", predecessorState), Add("b", "Second"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:b"), ("kind", "dependency"),
                ("text", "First must finish."), ("relatedGoalRef", "new:a")));
        state = state with { Goals = state.Goals.Select(goal => goal.Alias == 1 ? goal with { SupportPending = pending } : goal).ToArray() };
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("set_state", ("goalRef", "g2"), ("state", "satisfied"))));
        var completed = Apply(state,
            Op("revise_goal", ("goalRef", "g1"), ("outcome", "First")),
            Op("set_state", ("goalRef", "g1"), ("state", "satisfied")),
            Op("set_state", ("goalRef", "g2"), ("state", "satisfied")));
        Assert.All(completed.Goals, goal => Assert.Equal("satisfied", goal.State));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Add("a", "First", "active"), Add("b", "Second", "satisfied"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:b"), ("kind", "dependency"),
                ("text", "First must finish."), ("relatedGoalRef", "new:a"))));
    }

    [Fact]
    public void SimultaneousSatisfactionCannotUseCircularPrerequisiteProof()
    {
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Add("a", "First", "satisfied"), Add("b", "Second", "satisfied"),
            Op("add_detail", ("newRef", "new:ab"), ("goalRef", "new:a"), ("kind", "dependency"),
                ("text", "Second must finish first."), ("relatedGoalRef", "new:b")),
            Op("add_detail", ("newRef", "new:ba"), ("goalRef", "new:b"), ("kind", "dependency"),
                ("text", "First must finish first."), ("relatedGoalRef", "new:a"))));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Add("parent", "Parent", "satisfied"), Add("child", "Child", "satisfied", "new:parent"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:child"), ("kind", "dependency"),
                ("text", "Parent must finish first."), ("relatedGoalRef", "new:parent"))));

        var completed = Apply(Empty,
            Add("a", "First", "satisfied"), Add("b", "Second", "satisfied"),
            Op("add_detail", ("newRef", "new:wait"), ("goalRef", "new:b"), ("kind", "dependency"),
                ("text", "First must finish first."), ("relatedGoalRef", "new:a")));
        Assert.All(completed.Goals, goal => Assert.Equal("satisfied", goal.State));
    }

    [Fact]
    public void SiblingsRetainStableAliasOrderAndUnsupportedReorderingIsRejected()
    {
        var result = Apply(Empty, Add("a", "A"), Add("b", "B"));
        Assert.Equal(new[] { "A", "B" }, result.Goals.Select(g => g.Outcome));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(result,
            Op("move_goal", ("goalRef", "g1"), ("parentRef", null), ("afterRef", "g2"))));
    }

    [Fact]
    public void ConstraintBindingUsesIdentityAndCannotChangeKind()
    {
        var state = Apply(Empty, Add("a", "A"), Add("b", "B"),
            Op("add_detail", ("newRef", "new:c"), ("goalRef", "new:a"), ("kind", "constraint"), ("text", "Read only.")),
            Op("bind_constraint", ("goalRef", "new:b"), ("detailRef", "new:c")));
        Assert.Single(Assert.Single(state.Goals, g => g.Alias == 2).ConstraintRefs);
        var released = Apply(state, Op("release_constraint", ("goalRef", "g2"), ("detailRef", "d3")));
        Assert.Empty(Assert.Single(released.Goals, g => g.Alias == 2).ConstraintRefs);
        Assert.Single(Assert.Single(released.Goals, g => g.Alias == 1).Details);
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("revise_detail", ("detailRef", "d3"), ("text", "Optional."), ("kind", "progress"))));
    }

    [Fact]
    public void RetractedConstraintBindingsCanBeReleasedButCannotBeAdded()
    {
        var initial = Apply(Empty, Add("a", "A"), Add("b", "B"),
            Op("add_detail", ("newRef", "new:c"), ("goalRef", "new:a"), ("kind", "constraint"),
                ("text", "Read only.")),
            Op("bind_constraint", ("goalRef", "new:b"), ("detailRef", "new:c")));
        var retracted = Apply(initial, Op("retract_detail", ("detailRef", "d3")));
        var released = Apply(retracted, Op("release_constraint", ("goalRef", "g2"), ("detailRef", "d3")));
        Assert.Empty(Assert.Single(released.Goals, goal => goal.Alias == 2).ConstraintRefs);
        Assert.True(Assert.Single(Assert.Single(released.Goals, goal => goal.Alias == 1).Details).Retracted);
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(released,
            Op("bind_constraint", ("goalRef", "g2"), ("detailRef", "d3"))));
        var together = Apply(initial,
            Op("retract_detail", ("detailRef", "d3")),
            Op("release_constraint", ("goalRef", "g2"), ("detailRef", "d3")));
        Assert.Empty(Assert.Single(together.Goals, goal => goal.Alias == 2).ConstraintRefs);
    }

    [Fact]
    public void ProgressConsolidationPreservesIdentityEvidenceAndUnfinishedRequirements()
    {
        var initial = Apply(Empty, Add("fix", "Fix viewport alignment"),
            Op("add_detail", ("newRef", "new:read"), ("goalRef", "new:fix"), ("kind", "progress"), ("text", "Inspected coordinate conversion.")),
            Op("add_detail", ("newRef", "new:cause"), ("goalRef", "new:fix"), ("kind", "progress"), ("text", "Identified coordinate mismatch.")),
            Op("add_detail", ("newRef", "new:independent"), ("goalRef", "new:fix"), ("kind", "progress"), ("text", "Keyboard navigation verified separately.")),
            Op("add_detail", ("newRef", "new:constraint"), ("goalRef", "new:fix"), ("kind", "constraint"), ("text", "Keep keyboard navigation working.")),
            Op("add_detail", ("newRef", "new:acceptance"), ("goalRef", "new:fix"), ("kind", "acceptance"), ("text", "Verify alignment in the viewport.")),
            Op("add_detail", ("newRef", "new:blocker"), ("goalRef", "new:fix"), ("kind", "blocker"), ("text", "Viewport access unavailable.")));
        var before = Assert.Single(initial.Goals);
        const string summary = "Coordinate mismatch identified; fix applied; viewport verification pending.";
        var revision = Op("revise_detail", ("detailRef", "d2"), ("text", summary));
        revision["evidenceRefs"] = new[] { "e1", "e2" };
        var result = PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new[] { revision, Op("retract_detail", ("detailRef", "d3")) }
        }), initial, new HashSet<string> { "e1", "e2" });

        var after = Assert.Single(result.Goals);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("active", after.State);
        var consolidated = Assert.Single(after.Details, detail => detail.Alias == 2);
        Assert.Equal(before.Details.Single(detail => detail.Alias == 2).Id, consolidated.Id);
        Assert.Equal(summary, consolidated.Text);
        Assert.Equal(new[] { "e1", "e2" }, consolidated.EvidenceRefs);
        Assert.True(after.Details.Single(detail => detail.Alias == 3).Retracted);
        Assert.All(before.Details.Where(detail => detail.Alias >= 4), detail =>
            Assert.Equal(detail, after.Details.Single(updated => updated.Id == detail.Id)));
        Assert.Equal(5, Assert.Single(PersistentGoalProjection.Create(Guid.NewGuid(), result, true).Goals).Details.Count);
        Assert.All(before.Details, detail => Assert.False(detail.Retracted));
        Assert.Equal("Inspected coordinate conversion.", before.Details.Single(detail => detail.Alias == 2).Text);
    }

    [Fact]
    public void RetractedDependencyDoesNotRequireItsHistoricalTargetInTheWorkingView()
    {
        var initial = Apply(Empty, Add("a", "Current work"));
        var oldTarget = Guid.NewGuid();
        var node = Assert.Single(initial.Goals);
        var historical = new PersistentGoalDetail(Guid.NewGuid(), 2, "dependency",
            "Obsolete prerequisite.", oldTarget, true, 1);
        var bounded = initial with
        {
            NextAlias = 3,
            Complete = false,
            Goals = [node with { Details = [historical] }]
        };
        var revised = Apply(bounded,
            Op("revise_goal", ("goalRef", "g1"), ("outcome", "Current work and verification")));
        Assert.Same(historical, Assert.Single(Assert.Single(bounded.Goals).Details));
        Assert.Equal(oldTarget, Assert.Single(Assert.Single(revised.Goals).Details).RelatedGoalId);
        Assert.Empty(Assert.Single(PersistentGoalProjection.Create(Guid.NewGuid(), revised, true).Goals).Details);
    }

    [Fact]
    public void GroundedReassertionClearsPendingSupportWithoutInventingLifecycleChange()
    {
        var state = Apply(Empty, Add("a", "Finished", "satisfied"));
        var pending = state with { Goals = state.Goals.Select(g => g with { SupportPending = true }).ToArray() };
        var supported = Apply(pending,
            Op("revise_goal", ("goalRef", "g1"), ("outcome", "Finished")),
            Op("set_state", ("goalRef", "g1"), ("state", "satisfied")));
        Assert.False(Assert.Single(supported.Goals).SupportPending);
        Assert.Equal("satisfied", Assert.Single(supported.Goals).State);
        Assert.Equal(state.Revision + 1, supported.Revision);
        Assert.Same(supported, Apply(supported, Op("set_state", ("goalRef", "g1"), ("state", "satisfied"))));
    }

    [Fact]
    public void ReassertingGoalCannotClearAnUnreviewedDetailAndNoOpDoesNotAdvanceRevision()
    {
        var state = Apply(Empty, Add("a", "Verify change"),
            Op("add_detail", ("newRef", "new:restriction"), ("goalRef", "new:a"),
                ("kind", "constraint"), ("text", "Approval required.")));
        var node = Assert.Single(state.Goals);
        var pending = state with
        {
            Goals = [node with { SupportPending = true,
            Details = [node.Details[0] with { SupportPending = true }] }]
        };
        Assert.Same(pending, Apply(pending));
        Assert.Same(pending, Apply(pending, Op("set_state", ("goalRef", "g1"), ("state", "active"))));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(pending,
            Op("set_focus", ("goalRef", "g1"), ("explanation", "Proceed"))));
        var reviewed = Apply(pending,
            Op("revise_goal", ("goalRef", "g1"), ("outcome", "Verify change")),
            Op("set_state", ("goalRef", "g1"), ("state", "active")),
            Op("revise_detail", ("detailRef", "d2"), ("text", "Approval required.")));
        Assert.False(Assert.Single(reviewed.Goals).SupportPending);
        Assert.False(Assert.Single(Assert.Single(reviewed.Goals).Details).SupportPending);
        Assert.Equal("active", Assert.Single(reviewed.Goals).State);
    }

    [Fact]
    public void PendingInheritedAndBoundConstraintsAreDerivedWithoutRewritingDescendants()
    {
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var detail = new PersistentGoalDetail(Guid.NewGuid(), 3, "constraint", "Approval required.", null, false, 1)
        { SupportPending = true };
        var parent = new PersistentGoal(parentId, 1, null, "Parent", "active", 1, [detail], [])
        { SupportPending = true };
        var child = new PersistentGoal(childId, 2, parentId, "Child", "active", 1, [], []);
        var state = new PersistentGoalState(1, 4, null, "Await review", [parent, child]);
        foreach (var candidate in new[] { state, state with { Goals = [parent, child with { ParentId = null, ConstraintRefs = [detail.Id] }] } })
        {
            Assert.Throws<GoalLedgerUnavailableException>(() => Apply(candidate,
                Op("set_focus", ("goalRef", "g2"), ("explanation", "Proceed"))));
            var projection = PersistentGoalProjection.Create(Guid.NewGuid(), candidate, false);
            Assert.True(Assert.Single(projection.Goals, goal => goal.Id == childId).SupportPending);
            Assert.True(Assert.Single(Assert.Single(projection.Goals, goal => goal.Id == parentId).Details).SupportPending);
            Assert.False(Assert.Single(candidate.Goals, goal => goal.Id == childId).SupportPending);
            var reviewed = Apply(candidate,
                Op("revise_goal", ("goalRef", "g1"), ("outcome", "Parent")),
                Op("revise_detail", ("detailRef", "d3"), ("text", "Approval required.")),
                Op("set_state", ("goalRef", "g1"), ("state", "active")),
                Op("set_focus", ("goalRef", "g2"), ("explanation", "Proceed")));
            Assert.False(Assert.Single(PersistentGoalProjection.Create(Guid.NewGuid(), reviewed, false).Goals,
                goal => goal.Id == childId).SupportPending);
        }
    }

    [Fact]
    public void DepthBoundAndDependencySelfReferenceRejectWithoutPartialState()
    {
        var deep = Enumerable.Range(1, 13).Select(i => Add("node" + i, "Node " + i,
            parent: i == 1 ? null : "new:node" + (i - 1))).ToArray();
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, deep));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, Add("a", "Done", "satisfied"),
            Op("add_detail", ("newRef", "new:self"), ("goalRef", "new:a"), ("kind", "dependency"),
                ("text", "Self prerequisite."), ("relatedGoalRef", "new:a"))));
    }

    [Fact]
    public void CompletionEvidenceDoesNotEraseOriginalAuthorization()
    {
        var initial = Apply(Empty, Add("a", "Authorized outcome"));
        var operation = Op("set_state", ("goalRef", "g1"), ("state", "satisfied"));
        operation["evidenceRefs"] = new[] { "e2" };
        var result = PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "apply", operations = new[] { operation } }),
            initial, new HashSet<string> { "e2" });
        var goal = Assert.Single(result.Goals);
        Assert.Equal("e1", Assert.Single(goal.IntentEvidenceRefs));
        Assert.Equal("e2", Assert.Single(goal.EvidenceRefs));
    }

    [Fact]
    public void ReviewingOneAssertionCannotCertifyIndependentPendingSupport()
    {
        var initial = Apply(Empty, Add("a", "Authorized outcome", "satisfied"));
        var pending = initial with { Goals = [initial.Goals[0] with { SupportPending = true }] };
        var revise = Op("revise_goal", ("goalRef", "g1"), ("outcome", "Authorized outcome"));
        revise["evidenceRefs"] = new[] { "intent-review" };
        var state = Op("set_state", ("goalRef", "g1"), ("state", "satisfied"));
        state["evidenceRefs"] = new[] { "completion-review" };
        PersistentGoalState Review(params Dictionary<string, object?>[] operations) =>
            PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new { decision = "apply", operations }),
                pending, new HashSet<string> { "intent-review", "completion-review" });
        Assert.True(Assert.Single(Review(revise).Goals).SupportPending);
        Assert.True(Assert.Single(Review(state).Goals).SupportPending);
        var reviewed = Assert.Single(Review(revise, state).Goals);
        Assert.False(reviewed.SupportPending);
        Assert.Contains("intent-review", reviewed.IntentEvidenceRefs);
        Assert.Equal("completion-review", Assert.Single(reviewed.EvidenceRefs));
    }

    [Fact]
    public void ConstraintBindingsConsumeTheValidationBudget()
    {
        var details = Enumerable.Range(2, 512).Select(alias =>
            new PersistentGoalDetail(Guid.NewGuid(), alias, "constraint", "Keep restriction " + alias, null, false, 1)).ToArray();
        var goal = new PersistentGoal(Guid.NewGuid(), 1, null, "Bounded task", "active", 1, details,
            details.Select(detail => detail.Id).ToArray());
        var state = new PersistentGoalState(1, 514, null, "Bounded task", [goal]);
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("revise_goal", ("goalRef", "g1"), ("outcome", "Bounded task"))));
    }

    [Fact]
    public void TextBoundsCountUnicodeScalarsAndRejectTransportWhitespace()
    {
        var text = string.Concat(Enumerable.Repeat("🚀", 500));
        var state = Apply(Empty, Add("a", text));
        Assert.Equal(text, Assert.Single(state.Goals).Outcome);
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, Add("a", text + "🚀")));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, Add("a", " leading space")));
    }

    [Fact]
    public void MovingAndRefiningGoalPreserveItsIndependentStateProof()
    {
        var initial = Apply(Empty, Add("a", "Authorized outcome", "satisfied"));
        var revise = Op("revise_goal", ("goalRef", "g1"), ("outcome", "Refined authorized outcome"));
        revise["evidenceRefs"] = new[] { "e2" };
        var result = PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "apply", operations = new[] { revise } }),
            initial, new HashSet<string> { "e2" });
        var goal = Assert.Single(result.Goals);
        Assert.Equal(new[] { "e1", "e2" }, goal.IntentEvidenceRefs);
        Assert.Equal("e1", Assert.Single(goal.EvidenceRefs));
    }

    [Theory]
    [InlineData("{\"decision\":\"apply\",\"decision\":\"apply\",\"operations\":[]}")]
    [InlineData("{\"decision\":\"apply\",\"operations\":[],\"unexpected\":true}")]
    [InlineData("{\"decision\":\"apply\",\"operations\":null}")]
    public void MalformedObjectsAreRejected(string json) =>
        Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(json, Empty, Evidence));

    [Fact]
    public void UnknownEvidenceWrongRefKindsAndDuplicateFieldChangesAreRejected()
    {
        var add = Add("a", "A"); add["evidenceRefs"] = new[] { "unseen" };
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, add));
        var state = Apply(Empty, Add("a", "A"));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("revise_detail", ("detailRef", "g1"), ("text", "Wrong kind"))));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state,
            Op("set_state", ("goalRef", "g1"), ("state", "paused")),
            Op("set_state", ("goalRef", "g1"), ("state", "cancelled"))));
    }

    [Fact]
    public void SubmissionInstructionsDescribeEverySchemaOperationAndExampleApplies()
    {
        var function = PersistentGoalLedgerContract.SubmissionFunction;
        Assert.Equal("submit_goal_delta", function.Name);
        Assert.Equal("object", function.Parameters.GetProperty("type").GetString());
        var operations = function.Parameters.GetProperty("properties")
            .GetProperty("operations").GetProperty("items").GetProperty("anyOf");
        foreach (var operation in operations.EnumerateArray())
        {
            var name = operation.GetProperty("properties").GetProperty("op").GetProperty("const").GetString()!;
            var signature = PersistentGoalLedgerContract.OperationInstructions.Split("; ")
                .Single(part => part.Contains(name + "(", StringComparison.Ordinal));
            foreach (var field in operation.GetProperty("required").EnumerateArray()
                .Select(value => value.GetString()!).Except(["op", "reason", "evidenceRefs"]))
                Assert.Contains(field, signature, StringComparison.Ordinal);
        }
        var instructions = PersistentGoalLedgerContract.OperationInstructions;
        var example = instructions[instructions.IndexOf("{\"decision\"", StringComparison.Ordinal)..]
            .Replace("<supplied evidenceRef>", "e1", StringComparison.Ordinal);
        var result = PersistentGoalLedgerContract.Apply(example, Empty, Evidence);
        Assert.Equal("active", Assert.Single(result.Goals).State);
        Assert.Contains("authorizes recording it even when execution is deferred", GoalLedgerObserver.SystemPrompt);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("satisfied")]
    [InlineData("cancelled")]
    public void FocusedGoalLifecycleChangeClearsFocusAtomicallyAndCanReopen(string lifecycle)
    {
        var state = Apply(Empty, Add("a", "A"),
            Op("set_focus", ("goalRef", "new:a"), ("explanation", "Work on A")));
        var change = Op("set_state", ("goalRef", "g1"), ("state", lifecycle));
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => Apply(state, change,
            Op("set_focus", ("goalRef", "g1"), ("explanation", "Invalid explicit selection"))));
        Assert.Equal("Primary focus g1 is not active. Focus an active goal, or use set_focus with goalRef=null.", error.Message);
        Assert.Equal("active", Assert.Single(state.Goals).State);
        var updated = Apply(state, change);
        Assert.Null(updated.FocusGoalId);
        Assert.Equal(lifecycle, Assert.Single(updated.Goals).State);
        var reopened = Apply(updated,
            Op("set_state", ("goalRef", "g1"), ("state", "active")),
            Op("set_focus", ("goalRef", "g1"), ("explanation", "Resume A")));
        Assert.Equal(state.FocusGoalId, reopened.FocusGoalId);
        Assert.Equal(state.Goals[0].Id, Assert.Single(reopened.Goals).Id);
        Assert.Contains("automatically clears existing focus", GoalLedgerObserver.SystemPrompt);
    }

    [Fact]
    public void LifecycleCleanupPreservesExplicitFocusReassignmentRegardlessOfOrder()
    {
        var state = Apply(Empty, Add("a", "A"), Add("b", "B"),
            Op("set_focus", ("goalRef", "new:a"), ("explanation", "Work on A")));
        var complete = Op("set_state", ("goalRef", "g1"), ("state", "satisfied"));
        var focus = Op("set_focus", ("goalRef", "g2"), ("explanation", "Work on B"));
        foreach (var batch in new[] { new[] { complete, focus }, new[] { focus, complete } })
        {
            var result = Apply(state, batch);
            Assert.Equal(state.Goals.Single(g => g.Alias == 2).Id, result.FocusGoalId);
            Assert.Equal("Work on B", result.Focus);
        }
        Assert.Equal("active", state.Goals.Single(g => g.Alias == 1).State);
    }

    [Theory]
    [InlineData("goalRefs", "g99", "d99")]
    [InlineData("detailRefs", "d99", "g99")]
    public void ContextFunctionParametersExposeExistingTypedAliases(string field, string valid, string wrongKind)
    {
        var item = PersistentGoalLedgerContract.SubmissionFunction.Parameters.GetProperty("properties")
            .GetProperty("requests").GetProperty("anyOf")[0].GetProperty("properties").GetProperty(field).GetProperty("items");
        var pattern = item.GetProperty("pattern").GetString()!;
        Assert.Matches(pattern, valid);
        foreach (var invalid in new[] { wrongKind, "new:future", "0", "g0", "d0" })
        {
            Assert.DoesNotMatch(pattern, invalid);
            Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
                JsonSerializer.Serialize(new { decision = "need_context", requests = new Dictionary<string, string[]> { [field] = [invalid] } }),
                Empty, Evidence));
        }
        var request = Assert.Throws<PersistentGoalContextRequestException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "need_context", requests = new Dictionary<string, string[]> { [field] = [valid] } }),
            Empty, Evidence));
        Assert.Equal(valid, Assert.Single(request.Refs));
    }

    [Theory]
    [InlineData("g99")]
    [InlineData("d99")]
    [InlineData("new:future")]
    [InlineData("not-an-event")]
    [InlineData("123456781234123412341234567890ab")]
    public void ContextEvidenceReferencesRejectAliasesAndNonCanonicalUuidText(string invalid)
    {
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "need_context", requests = new { evidenceRefs = new[] { invalid } } }),
            Empty, Evidence));
        Assert.True(error.ProposalRejected);
        Assert.Contains("source-event UUIDs", error.Message);
        Assert.Contains("goalRefs", error.Message);
        Assert.Contains("detailRefs", error.Message);
    }

    [Fact]
    public void ContextEvidenceReferencesPreserveValidEventIdentity()
    {
        const string reference = "12345678-1234-1234-1234-1234567890ab";
        var request = Assert.Throws<PersistentGoalContextRequestException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "need_context", requests = new { evidenceRefs = new[] { reference } } }),
            Empty, Evidence));
        Assert.Equal(reference, Assert.Single(request.Refs));
    }

    [Fact]
    public void GenerationSchemaOmitsUnsupportedUniquenessButReceiptStillRejectsDuplicates()
    {
        Assert.DoesNotContain("uniqueItems", PersistentGoalLedgerContract.SubmissionFunction.Parameters.GetRawText());
        var add = Add("a", "A");
        add["evidenceRefs"] = new[] { "e1", "e1" };
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, add));
        foreach (var field in new[] { "goalRefs", "detailRefs", "evidenceRefs" })
        {
            var json = JsonSerializer.Serialize(new
            {
                decision = "need_context",
                requests = new Dictionary<string, string[]> { [field] = ["e1", "e1"] }
            });
            Assert.Throws<GoalLedgerUnavailableException>(() =>
                PersistentGoalLedgerContract.Apply(json, Empty, Evidence));
        }
    }

    [Fact]
    public void CapacityAndContextResponsesNeverProduceReplacementState()
    {
        Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            "{\"decision\":\"capacity_exceeded\",\"reason\":\"Too much relevant work.\"}", Empty, Evidence));
        var request = Assert.Throws<PersistentGoalContextRequestException>(() => PersistentGoalLedgerContract.Apply(
            "{\"decision\":\"need_context\",\"requests\":{\"goalRefs\":[\"g99\"]}}", Empty, Evidence));
        Assert.Equal("g99", Assert.Single(request.Refs));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty,
            Enumerable.Range(0, 65).Select(i => Add("a" + i, "Goal " + i)).ToArray()));
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("cancelled")]
    public void AncestorLifecycleCascadeClearsImplicitChildFocus(string state)
    {
        var before = Apply(Empty, Add("parent", "Parent"), Add("child", "Child", parent: "new:parent"),
            Op("set_focus", ("goalRef", "new:child"), ("explanation", "Work on the child.")));
        var after = Apply(before, Op("set_state", ("goalRef", "g1"), ("state", state)));
        Assert.Null(after.FocusGoalId);
        Assert.All(after.Goals, goal => Assert.Equal(state, goal.State));
        Assert.NotNull(before.FocusGoalId);
        Assert.All(before.Goals, goal => Assert.Equal("active", goal.State));
        Assert.Equal(before.Revision + 1, after.Revision);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("cancelled")]
    public void ExplicitInvalidFocusStillRejectsAncestorCascade(string state)
    {
        var before = Apply(Empty, Add("parent", "Parent"), Add("child", "Child", parent: "new:parent"));
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(before,
            Op("set_state", ("goalRef", "g1"), ("state", state)),
            Op("set_focus", ("goalRef", "g2"), ("explanation", "Invalid new selection."))));
        Assert.All(before.Goals, goal => Assert.Equal("active", goal.State));
    }

    [Fact]
    public void MovingFocusedChildOutBeforeCancellationKeepsFocus()
    {
        var before = Apply(Empty, Add("parent", "Parent"), Add("child", "Child", parent: "new:parent"),
            Op("set_focus", ("goalRef", "new:child"), ("explanation", "Keep working.")));
        var after = Apply(before,
            Op("set_state", ("goalRef", "g1"), ("state", "cancelled")),
            Op("move_goal", ("goalRef", "g2"), ("parentRef", null)));
        Assert.Equal(before.FocusGoalId, after.FocusGoalId);
        Assert.Equal("active", Assert.Single(after.Goals, goal => goal.Alias == 2).State);
    }

    [Theory]
    [InlineData("\"PRIVATE_REASON\"")]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"\"")]
    [InlineData("\"a\\u0000b\"")]
    public void OnlyValidCapacityDeclinesAreTerminalAndReasonsNeverLeak(string reason)
    {
        var error = Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            "{\"decision\":\"capacity_exceeded\",\"reason\":" + reason + "}", Empty, Evidence));
        Assert.Equal(reason != "\"PRIVATE_REASON\"", error.ProposalRejected);
        Assert.DoesNotContain("PRIVATE", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("outcome")]
    [InlineData("reason")]
    public void GoalValuesRejectDecodedNulBeforePersistence(string field)
    {
        var operation = Add("goal", "Allowed");
        operation[field] = "before\0after";
        Assert.Throws<GoalLedgerUnavailableException>(() => Apply(Empty, operation));
    }

    [Fact]
    public void GoalReferenceArraysRejectNulEvenWhenSuppliedAsEvidence()
    {
        var operation = Add("goal", "Allowed");
        operation["evidenceRefs"] = new[] { "e\0id" };
        Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "apply", operations = new[] { operation } }),
            Empty, new HashSet<string> { "e\0id" }));
    }

    [Theory]
    [InlineData("query")]
    [InlineData("evidenceRefs")]
    public void ContextRequestsRejectNulBeforeStorageSearch(string field)
    {
        var requests = new Dictionary<string, object> { [field] = field == "query" ? "x\0y" : new[] { "x\0y" } };
        Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "need_context", requests }), Empty, Evidence));
    }

}
