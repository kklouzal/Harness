using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalProgressSummaryTests
{
    internal static readonly string Evidence = Guid.Parse("c01cb445-83bf-4e7d-b00b-cadbc07e6752").ToString();
    internal static PersistentGoalState State()
    {
        var goal = new PersistentGoal(Guid.NewGuid(), 1, null, "Fix parser and verify its behavior", "active", 1,
        [
            new(Guid.NewGuid(), 2, "progress", "Parser mismatch found; a correction is implemented.", null, false, 1) { EvidenceRefs = [Evidence] },
            new(Guid.NewGuid(), 3, "progress", "Targeted tests pass; live verification is pending.", null, false, 1) { EvidenceRefs = [Evidence] },
            new(Guid.NewGuid(), 4, "constraint", "Do not change production data.", null, false, 1) { EvidenceRefs = [Evidence] }
        ], [])
        { EvidenceRefs = [Evidence] };
        return new(1, 5, goal.Id, "Verify parser behavior", [goal]);
    }

    [Fact]
    public void ReferencesOnlySchemaIsPrivateAndSortsTheSelectionCanonically()
    {
        Assert.Equal(new[] { "d2", "d3" }, GoalProgressSummary.Parse("{\"detailRefs\":[\"d3\",\"d2\"]}"));
        var properties = GoalProgressSummary.Schema.GetProperty("properties").EnumerateObject().ToArray();
        Assert.Equal("detailRefs", Assert.Single(properties).Name);
        Assert.False(GoalProgressSummary.Schema.GetProperty("additionalProperties").GetBoolean());
        Assert.DoesNotContain(HarnessToolCatalog.All, tool => tool.Name == GoalProgressSummary.Name);
        Assert.Equal("goal_summarize", GoalProgressSummary.Function.Name);
    }

    [Fact]
    public void HelperIsAdvertisedOnlyWhenSupportedCurrentProgressExists()
    {
        Assert.False(GoalProgressSummary.HasEligibleProgress(null));
        Assert.False(GoalProgressSummary.HasEligibleProgress(new(0, 1, null, "No current goals", [])));
        var state = State();
        Assert.True(GoalProgressSummary.HasEligibleProgress(state));
        Assert.False(GoalProgressSummary.HasEligibleProgress(state with
        { Goals = [state.Goals[0] with { SupportPending = true }] }));
        Assert.False(GoalProgressSummary.HasEligibleProgress(state with
        { Goals = [state.Goals[0] with { Details = [state.Goals[0].Details[2]] }] }));
    }

    [Theory]
    [InlineData("satisfied")]
    [InlineData("cancelled")]
    public void ClosedGoalProgressIsNeverOfferedOrAcceptedForConsolidation(string closed)
    {
        var state = State();
        var done = state with { FocusGoalId = null, Goals = [state.Goals[0] with { State = closed }] };
        Assert.False(GoalProgressSummary.HasEligibleProgress(done));
        var rejected = Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(done, ["d2", "d3"]));
        Assert.Contains("need no consolidation", rejected.Message);
        Assert.True(GoalProgressSummary.HasEligibleProgress(done with { Goals = [done.Goals[0] with { State = "paused" }] }));
    }

    [Fact]
    public void LargestAllowedSourceMatrixAndUnicodeResultFitTheBoundedToolResponse()
    {
        var state = State();
        var refs = Enumerable.Range(0, 32).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var details = Enumerable.Range(2, 16).Select(i => state.Goals[0].Details[0] with
        { Id = Guid.NewGuid(), Alias = i, EvidenceRefs = refs }).ToArray();
        state = state with { Goals = [state.Goals[0] with { Details = details }] };
        var selected = GoalProgressSummary.Select(state, details.Select(GoalProgressSummary.DetailRef).ToArray());
        var result = GoalProgressSummary.SerializeResult(GoalProgressSummary.Success(selected,
            string.Concat(Enumerable.Repeat("😀", 4096))), 0, false);
        Assert.InRange(Encoding.UTF8.GetByteCount(result), 1, GoalProgressSummary.MaximumResultBytes);
        using var payload = JsonDocument.Parse(result);
        Assert.Equal(16, payload.RootElement.GetProperty("sourceDetails").GetArrayLength());
        Assert.Equal(4096, payload.RootElement.GetProperty("characterCount").GetInt32());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"detailRefs\":[]}")]
    [InlineData("{\"detailRefs\":null}")]
    [InlineData("{\"detailRefs\":\"d2\"}")]
    [InlineData("{\"detailRefs\":[\"d2\"],\"text\":\"model-authored summary\"}")]
    [InlineData("{\"detailRefs\":[\"d2\"],\"detailRefs\":[\"d3\"]}")]
    [InlineData("{\"detailRefs\":[\"d2\",\"d2\"]}")]
    [InlineData("{\"detailRefs\":[\"g1\"]}")]
    [InlineData("{\"detailRefs\":[\"new:progress\"]}")]
    [InlineData("{\"detailRefs\":[\"d0\"]}")]
    [InlineData("{\"detailRefs\":[\"d02\"]}")]
    [InlineData("{\"detailRefs\":[\"d9223372036854775808\"]}")]
    [InlineData("{\"detailRefs\":[\" d2\"]}")]
    [InlineData("{\"detailRefs\":[\"d2\\u0000\"]}")]
    [InlineData("{\"detailRefs\":[\"d\\uD800\"]}")]
    [InlineData("{\"detailRefs\":[123]}")]
    public void InvalidArgumentsNeverBecomeAProviderWritingTask(string json) =>
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Parse(json));

    [Fact]
    public void CardinalityAndByteLimitsAreIndependentOfTheModelSchema()
    {
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Parse(JsonSerializer.Serialize(new
        { detailRefs = Enumerable.Range(1, 17).Select(i => "d" + i) })));
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Parse(new string(' ', 4096) + "{}"));
        Assert.Equal("d9223372036854775807", Assert.Single(GoalProgressSummary.Parse("{\"detailRefs\":[\"d9223372036854775807\"]}")));
    }

    [Fact]
    public void OnlyCurrentSupportedProgressForOneGoalCanBeSelected()
    {
        var state = State();
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(state, ["d4"]));
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(state, ["d999"]));
        foreach (var changed in new[]
        {
            state.Goals[0].Details[0] with { Retracted = true },
            state.Goals[0].Details[0] with { SupportPending = true },
            state.Goals[0].Details[0] with { EvidenceRefs = [] }
        })
        {
            var altered = state with { Goals = [state.Goals[0] with { Details = [changed] }] };
            Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(altered, ["d2"]));
        }
        var other = state.Goals[0] with
        {
            Id = Guid.NewGuid(),
            Alias = 8,
            Details = [state.Goals[0].Details[0] with { Id = Guid.NewGuid(), Alias = 9 }]
        };
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(state with { Goals = [state.Goals[0], other] }, ["d2", "d9"]));
        Assert.Equal("active", state.Goals[0].State);
        Assert.False(state.Goals[0].Details[0].Retracted);
    }

    [Fact]
    public void OneSupportedRowCannotLendItsEvidenceToAnUnsupportedNeighbor()
    {
        var state = State();
        var goal = state.Goals[0];
        var incomplete = state with
        {
            Goals = [goal with { Details =
            [goal.Details[0] with { EvidenceRefs = [] }, goal.Details[1], goal.Details[2]] }]
        };
        Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(incomplete, ["d2", "d3"]));
    }

    [Fact]
    public void EvidenceIdentityIsCanonicalizedWithoutCreatingANewObservation()
    {
        var state = State();
        var goal = state.Goals[0];
        state = state with
        {
            Goals = [goal with { Details = [goal.Details[0] with
            { EvidenceRefs = [Evidence.ToUpperInvariant(), "{" + Evidence + "}"] }] }]
        };
        var selection = GoalProgressSummary.Select(state, ["d2"]);
        Assert.Equal(Evidence, Assert.Single(selection.EvidenceRefs));
        var result = GoalProgressSummary.Success(selection, "Implementation complete; verification pending.");
        Assert.Equal(Evidence, Assert.Single(Assert.Single(result.SourceDetails).EvidenceRefs));
    }

    [Fact]
    public void SummarizerReceivesTheSelectedRowsAndRequirementsNotAnEntireConversation()
    {
        var selection = GoalProgressSummary.Select(State(), ["d2", "d3"]);
        var prompt = GoalProgressSummary.CreatePrompt(selection);
        Assert.Equal(2, prompt.Count);
        Assert.Contains("no more than 1024", prompt[0].Content);
        using var input = JsonDocument.Parse(prompt[1].Content!);
        Assert.Equal(2, input.RootElement.GetProperty("selectedProgress").GetArrayLength());
        Assert.Equal("d4", input.RootElement.GetProperty("contextualRequirements")[0].GetProperty("detailRef").GetString());
        Assert.Equal(1024, input.RootElement.GetProperty("maximumCharacters").GetInt32());
        Assert.False(input.RootElement.TryGetProperty("conversation", out _));
        Assert.Equal(new[] { Evidence }, selection.EvidenceRefs);
    }

    [Theory]
    [InlineData(500, false, 1, true)]
    [InlineData(1024, false, 1, true)]
    [InlineData(1025, true, 2, true)]
    [InlineData(1600, true, 2, true)]
    [InlineData(2048, true, 2, true)]
    [InlineData(2049, true, 3, false)]
    [InlineData(4096, true, 4, false)]
    public void CompleteSummaryHasExactCountsAndHonestTwoEntryCapacity(int length, bool split, int minimum, bool fits)
    {
        var text = string.Concat(Enumerable.Repeat("😀", length));
        var result = GoalProgressSummary.Success(GoalProgressSummary.Select(State(), ["d2", "d3"]), text);
        using var body = JsonDocument.Parse(GoalProgressSummary.SerializeResult(result, 1, false));
        Assert.Equal(text, body.RootElement.GetProperty("summary").GetString());
        Assert.Equal(length, body.RootElement.GetProperty("characterCount").GetInt32());
        Assert.Equal(split, body.RootElement.GetProperty("splitRequired").GetBoolean());
        Assert.Equal(minimum, body.RootElement.GetProperty("minimumEntriesByCharacterCount").GetInt32());
        Assert.Equal(fits, body.RootElement.GetProperty("fitsTwoEntriesByCharacterCount").GetBoolean());
        Assert.False(body.RootElement.GetProperty("ledgerChanged").GetBoolean());
        Assert.Equal(Evidence, body.RootElement.GetProperty("evidenceRefs")[0].GetString());
        Assert.Equal(2, body.RootElement.GetProperty("sourceDetails").GetArrayLength());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"summary\":\"do not accept containers\"}")]
    [InlineData("\"quoted JSON output\"")]
    [InlineData("```summary```")]
    [InlineData("before\0after")]
    public void InvalidSummaryIsNotTruncatedOrUsedAsProgress(string text) =>
        Assert.Throws<ProviderProtocolException>(() => GoalProgressSummary.Success(GoalProgressSummary.Select(State(), ["d2"]), text));

    [Fact]
    public void ExcessiveOrMalformedOutputCannotBeTurnedIntoAFalseSuccess()
    {
        var selection = GoalProgressSummary.Select(State(), ["d2"]);
        Assert.Throws<ProviderProtocolException>(() => GoalProgressSummary.Success(selection, new string('x', 4097)));
        Assert.Throws<ProviderProtocolException>(() => GoalProgressSummary.Success(selection, new string((char)0xd800, 1)));
    }

    [Fact]
    public void TwoSupportedEntriesCommitTogetherOrNotAtAll()
    {
        var original = State();
        var summary = new string('a', 400) + new string('b', 400);
        var returned = GoalProgressSummary.Success(GoalProgressSummary.Select(original, ["d2", "d3"]), summary);
        Dictionary<string, object?> Op(string name, string detail, string text) => new()
        { ["op"] = name, ["detailRef"] = detail, ["text"] = text, ["evidenceRefs"] = returned.EvidenceRefs, ["reason"] = "Preserve supported progress and its pending verification." };
        var operations = new[] { Op("revise_detail", "d2", summary[..400]), Op("revise_detail", "d3", summary[400..]) };
        var applied = PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new { decision = "apply", operations }), original,
            new HashSet<string> { Evidence });
        Assert.Equal(summary[..400], applied.Goals[0].Details[0].Text);
        Assert.Equal(summary[400..], applied.Goals[0].Details[1].Text);
        Assert.Equal(original.Goals[0].Details[2], applied.Goals[0].Details[2]);
        operations[1]["text"] = new string('b', 1025);
        Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalLedgerContract.Apply(
            JsonSerializer.Serialize(new { decision = "apply", operations }), original, new HashSet<string> { Evidence }));
        Assert.Equal("Parser mismatch found; a correction is implemented.", original.Goals[0].Details[0].Text);
    }

    [Fact]
    public void FeedbackPairsPreserveProviderIdsAndMalformedArgumentsRemainInErrorData()
    {
        var call = new HarnessToolCall("call_0", GoalProgressSummary.Name, "{\"detailRefs\":[\"d2\"]}");
        var first = GoalLedgerObserver.CreateSummaryFeedback(call, "{\"status\":\"summarized\"}");
        var second = GoalLedgerObserver.CreateSummaryFeedback(call, "{\"cached\":true}");
        Assert.Equal("call_0", first[0].ToolCalls[0].CallId);
        Assert.Equal("call_0", second[0].ToolCalls[0].CallId);
        Assert.Equal(first[0].ToolCalls[0].CallId, first[1].ToolCallId);
        HarnessTranscript.Validate([HarnessMessage.User("task"), .. first, .. second]);
        var large = GoalLedgerObserver.CreateSummaryFeedback(call with { ArgumentsJson = new string('x', 4097) }, "invalid");
        Assert.Equal("{}", large[0].ToolCalls[0].ArgumentsJson);
        using var raw = JsonDocument.Parse(large[1].Content!);
        Assert.Equal(new string('x', 4097), raw.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
        Assert.True(GoalLedgerObserver.FeedbackBytes(first) > first[1].Content!.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithdrawnBoundConstraintsDoNotBlockOrEnterTheSummary(bool inherited)
    {
        var state = State();
        var goal = state.Goals[0];
        var withdrawn = goal.Details[2] with { Retracted = true };
        var owner = goal with { Details = [goal.Details[0], goal.Details[1], withdrawn], ConstraintRefs = [withdrawn.Id] };
        if (inherited)
        {
            var child = goal with
            {
                Id = Guid.NewGuid(),
                Alias = 5,
                ParentId = owner.Id,
                Details = [goal.Details[0] with { Id = Guid.NewGuid(), Alias = 6 }],
                ConstraintRefs = []
            };
            state = state with { Goals = [owner, child] };
        }
        else state = state with { Goals = [owner] };
        var selected = GoalProgressSummary.Select(state, [inherited ? "d6" : "d2"]);
        Assert.DoesNotContain(selected.Context, detail => detail.Id == withdrawn.Id);
        Assert.DoesNotContain(withdrawn.Text, GoalProgressSummary.CreatePrompt(selected)[1].Content!);
        Assert.Contains(withdrawn.Id, state.Goals[0].ConstraintRefs);
        Assert.True(state.Goals[0].Details[2].Retracted);
    }

    [Fact]
    public void ActiveBoundConstraintMustStillExistAndBeAConstraint()
    {
        var state = State();
        var goal = state.Goals[0];
        foreach (var invalid in new[] { Guid.NewGuid(), goal.Details[0].Id })
            Assert.Throws<GoalSummaryRequestException>(() => GoalProgressSummary.Select(
                state with { Goals = [goal with { ConstraintRefs = [invalid] }] }, ["d2"]));
        var supported = GoalProgressSummary.Select(
            state with { Goals = [goal with { ConstraintRefs = [goal.Details[2].Id] }] }, ["d2"]);
        Assert.Equal(goal.Details[2], Assert.Single(supported.Context));
    }

    [Theory]
    [InlineData("{\"detailRefs\":[")]
    [InlineData("not JSON")]
    [InlineData("{\"detailRefs\":[\"d2\"],\"detailRefs\":[\"d3\"]}")]
    [InlineData("{\"detailRefs\":[\"d\\uD800\"]}")]
    [InlineData("{\"detailRefs\":[\"d2\\u0000\"]}")]
    public void InvalidHelperArgumentsCannotPoisonTheNextTemplatesToolHistory(string arguments)
    {
        const string failure = "{\"status\":\"invalid_request\",\"ledgerChanged\":false}";
        var feedback = GoalLedgerObserver.CreateSummaryFeedback(
            new("call_0", GoalProgressSummary.Name, arguments), failure);
        var call = Assert.Single(feedback[0].ToolCalls);
        // Tokenizer templates may decode this string as JSON before they can
        // present the error to the model. The placeholder must itself decode.
        using var decoded = JsonDocument.Parse(call.ArgumentsJson);
        Assert.Empty(decoded.RootElement.EnumerateObject());
        using var error = JsonDocument.Parse(feedback[1].Content!);
        Assert.Equal("invalid_request", error.RootElement.GetProperty("status").GetString());
        Assert.Equal(arguments, error.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
        Assert.Equal(call.CallId, feedback[1].ToolCallId);
        HarnessTranscript.Validate([HarnessMessage.User("task"), .. feedback]);
    }

    [Fact]
    public void ValidSummaryFeedbackRetainsTheSelectionAndNormalizesOnlyItsRepresentation()
    {
        var feedback = GoalLedgerObserver.CreateSummaryFeedback(
            new("call_0", GoalProgressSummary.Name, " { \"detailRefs\" : [\"d3\",\"d2\"] } "), "result");
        Assert.Equal(new[] { "d2", "d3" }, GoalProgressSummary.Parse(feedback[0].ToolCalls[0].ArgumentsJson));
        using var result = JsonDocument.Parse(feedback[1].Content!);
        Assert.Equal("result", result.RootElement.GetProperty("result").GetString());
    }
}
