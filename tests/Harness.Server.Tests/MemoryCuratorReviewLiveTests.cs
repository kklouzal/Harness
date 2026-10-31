using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Reference-proposal assessment through the production contract. The shared
// opt-in driver captures the actual protocol; approval is not a truth oracle.
public sealed partial class MemoryRemediationLiveTests
{
    private static async Task<object> ReplayReviewAsync(JsonElement input, TensorFoldProviderAdapter adapter,
        ProviderConfig provider, CancellationToken token)
    {
        MemoryWikiValidation.ValidateModelText(input);
        var curator = input.GetProperty("curator");
        var requests = curator.GetProperty("editRequests");
        Assert.Equal(JsonValueKind.Array, requests.ValueKind);
        Assert.InRange(requests.GetArrayLength(), 1, MemoryCuratorWorker.BatchSize);
        Assert.All(requests.EnumerateArray(), request => Assert.Equal("remember", request.GetProperty("action").GetString()));
        var proposal = input.GetProperty("reviewProposal");
        Assert.Equal(JsonValueKind.Array, proposal.ValueKind);
        Assert.InRange(proposal.GetArrayLength(), 0, MemoryCuratorWorker.MaxOperations);
        Assert.All(proposal.EnumerateArray(), operation =>
            Assert.Contains(operation.GetProperty("action").GetString(), new[] { "append", "create" }));
        if (proposal.GetArrayLength() == 0)
        {
            CheckCuratorReviewExpectation(approved: true);
            return new { reviewMode = "empty_proposal_no_generation", approved = true, issues = Array.Empty<object>() };
        }

        var reviewSource = new Dictionary<string, object>
        {
            ["curator"] = curator,
            ["proposedAdditions"] = proposal.EnumerateArray().Select((operation, index) => new { operationIndex = index, operation }).ToArray()
        };
        // Optional outcomes are reviewed only when supplied. Reference claim-only
        // fixtures deliberately make no complete-batch coverage claim.
        if (input.TryGetProperty("outcomes", out var outcomes)) reviewSource.Add("outcomes", outcomes);
        var assessment = await MemoryCuratorSemanticReview.AssessAsync(new ProviderAdapterCatalog([adapter]), provider,
            JsonSerializer.Serialize(reviewSource), proposal.GetArrayLength(), HarnessPromptCaching.NoReuse, token);
        CheckCuratorReviewExpectation(assessment.Approved);
        return new
        {
            reviewMode = "production_model_assessment",
            reviewedOperations = proposal.GetArrayLength(),
            approved = assessment.Approved,
            issues = assessment.Issues.Select(issue => new { operationIndex = issue.OperationIndex, code = issue.Code }),
            thinking = true
        };
    }

    private static void CheckCuratorReviewExpectation(bool approved)
    {
        var expected = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_REVIEW_EXPECT");
        if (expected is null) return;
        Assert.Contains(expected, new[] { "approve", "reject" });
        Assert.Equal(expected == "approve", approved);
    }
}
