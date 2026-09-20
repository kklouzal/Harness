using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalProposalRepairTests
{
    private static readonly IReadOnlySet<string> Evidence = new HashSet<string> { "e1" };

    [Fact]
    public void CanonicalJsonIgnoresWhitespaceAndObjectPropertyOrder()
    {
        var first = GoalProposalRepair.CanonicalJson(
            "{\"decision\":\"apply\",\"operations\":[{\"op\":\"set_focus\",\"goalRef\":null}]}");
        var reordered = GoalProposalRepair.CanonicalJson(
            " { \"operations\" : [ { \"goalRef\" : null, \"op\" : \"set_focus\" } ], \"decision\" : \"apply\" } ");
        var changed = GoalProposalRepair.CanonicalJson(
            "{\"decision\":\"apply\",\"operations\":[{\"op\":\"set_focus\",\"goalRef\":\"g1\"}]}");

        Assert.NotNull(first);
        Assert.Equal(first, reordered);
        Assert.NotEqual(first, changed);
        Assert.Null(GoalProposalRepair.CanonicalJson("{\"duplicate\":1,\"duplicate\":2}"));
    }

    [Fact]
    public void OversizedProgressRevisionGetsAValidatedNontruncatingSplitCandidate()
    {
        var state = SeedProgressState();
        var firstSentence = "Established parser and transport behavior remains correct under the verified production path. ";
        var secondSentence = "The remaining work preserves every constraint and reruns the targeted integration checks before completion. ";
        var text = string.Concat(Enumerable.Repeat(firstSentence, 8))
            + string.Concat(Enumerable.Repeat(secondSentence, 6)).TrimEnd();
        Assert.InRange(text.EnumerateRunes().Count(), 1025, 2048);
        var proposal = JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new object[]
            {
                new
                {
                    op = "revise_detail", detailRef = "d2", text,
                    reason = "Preserve established progress without losing current qualifications.",
                    evidenceRefs = new[] { "e1" }
                }
            }
        });
        var violation = new GoalLedgerTextLengthViolation(
            "$.operations[0].revise_detail.text", text.EnumerateRunes().Count(), 1024, 600);

        var candidate = GoalProposalRepair.TryCreateSplitCandidate(
            proposal, state, Guid.NewGuid(), Evidence, [violation]);

        Assert.NotNull(candidate);
        Assert.Equal("split_progress_at_semantic_boundary", candidate.Strategy);
        Assert.Equal([violation.Path], candidate.RepairedPaths);
        using var document = JsonDocument.Parse(candidate.ArgumentsJson);
        var operations = document.RootElement.GetProperty("operations");
        Assert.Equal(2, operations.GetArrayLength());
        Assert.Equal("revise_detail", operations[0].GetProperty("op").GetString());
        Assert.Equal("add_detail", operations[1].GetProperty("op").GetString());
        Assert.Equal("progress", operations[1].GetProperty("kind").GetString());
        Assert.Equal("g1", operations[1].GetProperty("goalRef").GetString());
        var left = operations[0].GetProperty("text").GetString()!;
        var right = operations[1].GetProperty("text").GetString()!;
        Assert.InRange(left.EnumerateRunes().Count(), 1, 1024);
        Assert.InRange(right.EnumerateRunes().Count(), 1, 1024);
        Assert.Equal(NormalizeWhitespace(text), NormalizeWhitespace(left + " " + right));

        var applied = PersistentGoalLedgerContract.Apply(candidate.ArgumentsJson, state, Evidence);
        var progress = Assert.Single(applied.Goals).Details.Where(detail => detail.Kind == "progress").ToArray();
        Assert.Equal(2, progress.Length);
        Assert.Equal(left, progress[0].Text);
        Assert.Equal(right, progress[1].Text);
    }

    [Fact]
    public void OversizedNewProgressGetsTwoUniqueValidatedDetails()
    {
        var state = SeedProgressState();
        var sentence = "Current provider behavior is established and the remaining verification constraint is preserved. ";
        var text = string.Concat(Enumerable.Repeat(sentence, 13)).TrimEnd();
        Assert.InRange(text.EnumerateRunes().Count(), 1025, 2048);
        var proposal = JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new object[]
            {
                new
                {
                    op = "add_detail", newRef = "new:provider_progress", goalRef = "g1",
                    kind = "progress", text, reason = "Record supported provider state.",
                    evidenceRefs = new[] { "e1" }
                }
            }
        });
        var violation = new GoalLedgerTextLengthViolation(
            "$.operations[0].add_detail.text", text.EnumerateRunes().Count(), 1024, 600);

        var candidate = GoalProposalRepair.TryCreateSplitCandidate(
            proposal, state, Guid.NewGuid(), Evidence, [violation]);

        Assert.NotNull(candidate);
        using var document = JsonDocument.Parse(candidate.ArgumentsJson);
        var operations = document.RootElement.GetProperty("operations");
        Assert.Equal(2, operations.GetArrayLength());
        Assert.Equal("new:provider_progress", operations[0].GetProperty("newRef").GetString());
        Assert.Equal("new:progress_split", operations[1].GetProperty("newRef").GetString());
        var applied = PersistentGoalLedgerContract.Apply(candidate.ArgumentsJson, state, Evidence);
        Assert.Equal(3, Assert.Single(applied.Goals).Details.Count);
    }

    [Fact]
    public void SplitCandidateIsWithheldWhenAProgressSplitCannotBeProvenSafe()
    {
        var state = SeedProgressState();
        var unbroken = new string('x', 1284);
        var proposal = JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new[]
            {
                new
                {
                    op = "revise_detail", detailRef = "d2", text = unbroken,
                    reason = "Update progress.", evidenceRefs = new[] { "e1" }
                }
            }
        });
        var violation = new GoalLedgerTextLengthViolation(
            "$.operations[0].revise_detail.text", 1284, 1024, 600);

        Assert.Null(GoalProposalRepair.TryCreateSplitCandidate(
            proposal, state, Guid.NewGuid(), Evidence, [violation]));
        Assert.Null(GoalProposalRepair.TryCreateSplitCandidate(
            proposal, state, Guid.NewGuid(), Evidence,
            [violation with { Path = "$.operations[0].revise_detail.reason" }]));
        Assert.Null(GoalProposalRepair.TryCreateSplitCandidate(
            proposal, state, Guid.NewGuid(), Evidence,
            [violation with { ActualCharacters = 2049 }]));
    }

    private static PersistentGoalState SeedProgressState()
    {
        var empty = new PersistentGoalState(0, 1, null, "No work selected.", []);
        var json = JsonSerializer.Serialize(new
        {
            decision = "apply",
            operations = new object[]
            {
                new
                {
                    op = "add_goal", newRef = "new:goal", parentRef = (string?)null,
                    outcome = "Keep the parser correct", state = "active", origin = "user_explicit",
                    reason = "User authorized the work.", evidenceRefs = new[] { "e1" }
                },
                new
                {
                    op = "add_detail", newRef = "new:progress", goalRef = "new:goal",
                    kind = "progress", text = "Original verified progress.",
                    reason = "Record current state.", evidenceRefs = new[] { "e1" }
                }
            }
        });
        return PersistentGoalLedgerContract.Apply(json, empty, Evidence);
    }

    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
