using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Explicit opt-in only: bounded real inference, no database or application mutations.
public sealed class PrivateFunctionLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConfiguredVllmSubmitsMeaningfulGoalFunction()
    {
        var (provider, adapter) = CreateProvider();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var evidenceId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90");
        var state = new PersistentGoalState(0, 1, null, "", []);
        var messages = GoalLedgerObserver.CreatePrompt(null,
            [new(evidenceId, "user", "Our active goal is to produce and approve the ORBIT release checklist. Keep all artifacts local. Acknowledge this goal now; do not draft the checklist yet.", DateTime.UtcNow)],
            persistentState: state);
        var goal = await Submit(provider, adapter, timeout.Token, PersistentGoalLedgerContract.SubmissionFunction, messages, true);
        state = PersistentGoalLedgerContract.Apply(goal, state, new HashSet<string> { evidenceId.ToString() });
        Assert.Contains(state.Goals, g => g.State == "active" && g.Outcome.Contains("checklist", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(state.Goals.SelectMany(g => g.Details), d => d.Kind == "constraint");
    }

    [Fact]
    public async Task ConfiguredVllmSubmitsMeaningfulSkillFunctions()
    {
        var (provider, adapter) = CreateProvider();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(6));
        var evidenceId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90");
        // Controlled semantic fixture; these assertions are not production execution receipts.
        SkillLearningEvidence[] evidence = [new(evidenceId.ToString(), "tool",
            "Controlled CSV repair fixture: Python naive text.split(',') failed an exact row assertion because a quoted field contained a comma. Using csv.DictReader(io.StringIO(text.removeprefix('\\ufeff'))) preserved headers and fields. Checks passed for a BOM-prefixed header, two rows, a quoted comma, and an embedded newline. This establishes string parsing for this fixture, not byte identity or all CSV dialects.", false)];
        var discovered = await Submit(provider, adapter, timeout.Token, SkillLearningContract.DiscoveryFunction,
            SkillMessages(new { instruction = "Discover the reusable procedure demonstrated by this fixture.", evidence }), false);
        var routines = SkillLearningContract.Discovery(discovered, evidence).Routines;
        Assert.NotEmpty(routines);
        var candidateJson = await Submit(provider, adapter, timeout.Token, SkillLearningWorker.DistillationFunction,
            SkillMessages(new { instruction = "Distill this routine into a complete reusable procedure. No existing skill covers it.", routine = routines[0], evidence, related = Array.Empty<object>() }), false);
        var candidate = SkillLearningWorker.ParseCandidate(candidateJson, evidence);
        Assert.NotNull(candidate.Candidate);
        var workToken = Guid.Parse("e2825f64-4d8b-41ef-b207-e202b0a14310");
        var review = await Submit(provider, adapter, timeout.Token, SkillLearningContract.ReviewFunction,
            SkillMessages(new { instruction = "Review this candidate against supplied evidence; approve only if useful, grounded and bounded.", workToken, candidate = candidate.Candidate, evidence }), false);
        Assert.True(SkillLearningContract.Review(review, workToken, evidence));
    }

    private async Task<string> Submit(ProviderConfig provider, VllmProviderAdapter adapter, CancellationToken token,
        HarnessFunctionDefinition function, IReadOnlyList<HarnessMessage> prompt, bool thinking)
    {
        var options = new HarnessTextCompletionOptions(EnableThinking: thinking, Function: function);
        var counted = await adapter.CountPlainPromptTokensAsync(provider, prompt, options, token);
        HarnessTextCompletion result;
        try
        {
            result = await adapter.CompleteNonStreamingAsync(provider, prompt, 4096, 0,
                SkillLearningContract.MaxResponseBytes, HarnessPromptCaching.PreferReuse, options, token);
        }
        catch (ProviderFunctionSubmissionException exception)
        {
            output.WriteLine("{0}: counted={1}, usage={2}, rejected={3}", function.Name, counted,
                JsonSerializer.Serialize(exception.Usage), exception.FailureCategory);
            throw;
        }
        output.WriteLine("{0}: counted={1}, usage={2}, finish={3}, arguments={4}", function.Name, counted,
            JsonSerializer.Serialize(result.Usage), result.FinishReason, result.Content);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        return result.Content;
    }

    private static (ProviderConfig, VllmProviderAdapter) CreateProvider()
    {
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_FUNCTION_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_FUNCTION_MODEL");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_FUNCTION_BASE_URL and HARNESS_TEST_FUNCTION_MODEL for bounded real inference.");
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Private function evaluation",
            ProviderTypes.Vllm, new Uri(endpoint!), model!, TimeSpan.FromSeconds(120), true, 0);
        var factory = new Factory();
        var adapter = new VllmProviderAdapter(new(factory), new(factory), new(factory), new(factory));
        return (provider, adapter);
    }

    private static HarnessMessage[] SkillMessages(object value) =>
        [HarnessMessage.Instruction(SkillLearningContract.SystemPrompt), HarnessMessage.User(JsonSerializer.Serialize(value))];

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }
}
