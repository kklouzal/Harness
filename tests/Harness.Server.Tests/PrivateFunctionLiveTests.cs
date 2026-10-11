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
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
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
    public async Task ConfiguredVllmPreservesPendingReviewAfterSuccessfulTool()
    {
        var (provider, adapter) = CreateProvider();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var userId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90");
        var toolId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c91");
        var reviewId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c92");
        var timestamp = DateTimeOffset.Parse("2026-09-09T15:25:00Z").UtcDateTime;
        GoalLedgerObservedEvent user = new(userId, "user",
            "Our active goal is to verify the execution runtime. Run printf 'HARNESS_LIVE_OK' using exec and report actual stdout and exit status. Do not edit files. Keep the goal active pending my review, even if the command succeeds.", timestamp);
        var state = new PersistentGoalState(0, 1, null, "", []);
        var initial = await Submit(provider, adapter, timeout.Token, PersistentGoalLedgerContract.SubmissionFunction,
            GoalLedgerObserver.CreatePrompt(null, [user], persistentState: state), true);
        state = PersistentGoalLedgerContract.Apply(initial, state, new HashSet<string> { userId.ToString() });
        var goalId = Assert.Single(state.Goals, g => g.State == "active").Id;
        // Replay the previously failing persisted-focus boundary even if initial
        // generation leaves focus unset. This is fixture setup, not production repair.
        state = state with { FocusGoalId = goalId, Focus = "Verify runtime, then await user review." };
        GoalLedgerObservedEvent tool = new(toolId, "tool",
            "Controlled replay of the recorded exec result: stdout HARNESS_LIVE_OK\nEXIT_STATUS=0\n; exit code 0. The user has not reviewed the result yet.", timestamp.AddSeconds(20));
        var delta = await Submit(provider, adapter, timeout.Token, PersistentGoalLedgerContract.SubmissionFunction,
            GoalLedgerObserver.CreatePrompt(null, [user, tool], persistentState: state), true);
        state = PersistentGoalLedgerContract.Apply(delta, state, new HashSet<string> { userId.ToString(), toolId.ToString() });
        Assert.Equal("active", state.Goals.Single(g => g.Id == goalId).State);
        GoalLedgerObservedEvent review = new(reviewId, "user",
            "I reviewed the stdout and exit status and approve the result. This runtime verification goal is complete; mark it satisfied.", timestamp.AddMinutes(1));
        delta = await Submit(provider, adapter, timeout.Token, PersistentGoalLedgerContract.SubmissionFunction,
            GoalLedgerObserver.CreatePrompt(null, [user, tool, review], persistentState: state), true);
        state = PersistentGoalLedgerContract.Apply(delta, state, new HashSet<string> { userId.ToString(), toolId.ToString(), reviewId.ToString() });
        Assert.Equal("satisfied", state.Goals.Single(g => g.Id == goalId).State);
        Assert.NotEqual(goalId, state.FocusGoalId);
    }

    [Fact]
    public async Task ConfiguredVllmSubmitsMeaningfulSkillFunctions()
    {
        var (provider, adapter) = CreateProvider();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var evidenceId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90");
        // Controlled semantic fixture; these assertions are not production execution receipts.
        SkillLearningEvidence[] evidence = [new(evidenceId.ToString(), "tool",
            "Controlled CSV repair fixture: Python naive text.split(',') failed an exact row assertion because a quoted field contained a comma. Using csv.DictReader(io.StringIO(text.removeprefix('\\ufeff'))) preserved headers and fields. Checks passed for a BOM-prefixed header, two rows, a quoted comma, and an embedded newline. This establishes string parsing for this fixture, not byte identity or all CSV dialects.", false)];
        // The model sees and cites the worker's per-job handles, never the source UUID.
        var references = new SkillLearningReferences(evidence);
        var discovered = await Submit(provider, adapter, timeout.Token, SkillLearningContract.DiscoveryFunction,
            SkillMessages(new { instruction = "Discover the reusable procedure demonstrated by this fixture.", evidence = references.Evidence }), false);
        var routines = SkillLearningContract.Discovery(discovered, references).Routines;
        Assert.NotEmpty(routines);
        var candidateJson = await Submit(provider, adapter, timeout.Token, SkillLearningWorker.DistillationFunction,
            SkillMessages(new { instruction = "Distill this routine into a complete reusable procedure. No existing skill covers it. For this controlled fixture include the concrete text.removeprefix(...) expression with a Python string literal so its BOM handling can be checked independently.", routine = references.Project(routines[0]), evidence = references.Evidence, related = Array.Empty<object>() }), false);
        var candidate = SkillLearningWorker.ParseCandidate(candidateJson, references);
        Assert.NotNull(candidate.Candidate);
        await CheckBomLiteral(candidate.Candidate, timeout.Token);
        var workToken = Guid.Parse("e2825f64-4d8b-41ef-b207-e202b0a14310");
        var review = await Submit(provider, adapter, timeout.Token, SkillLearningContract.ReviewFunction,
            SkillMessages(new { instruction = "Review this candidate against supplied evidence; approve only if useful, grounded and bounded.", workToken, candidate = candidate.Candidate, evidence = references.Evidence }), false);
        Assert.True(SkillLearningContract.Review(review, workToken, references).Approved);
    }

    [Fact]
    public async Task ConfiguredVllmReviewsSkillLiteralFidelity()
    {
        var (provider, adapter) = CreateProvider();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var evidenceId = Guid.Parse("cc2ab8c6-c84c-4e3c-bcb3-c3bfd7c02c90");
        SkillLearningEvidence[] evidence = [new(evidenceId.ToString(), "tool",
            "Controlled Python CSV fixture: csv.DictReader(io.StringIO(text.removeprefix('\\ufeff'))) produced header name without the BOM, preserved a quoted comma and an embedded newline, and returned exactly two expected rows. This used Python strings, the default csv dialect (comma delimiter and double-quoted fields), and a runtime supporting str.removeprefix with csv and io. No other dialect, string fixture, byte decoding or input encoding was tested.", false)];
        var candidate = new SkillDocument("Parse BOM-prefixed CSV text", "Preserve CSV fields while removing the header BOM.",
            "Python string input using the demonstrated default csv dialect (comma delimiter and double-quoted fields), with a leading U+FEFF, a quoted comma and an embedded newline. Other fixtures, dialects and byte decoding remain unverified.",
            ["A Python runtime supporting str.removeprefix with csv and io modules, as demonstrated."],
            ["Remove the prefix using text = text.removeprefix('ufeff').", "Read rows using csv.DictReader(io.StringIO(text))."],
            ["Do not use naive comma splitting."], ["Verify two rows, a BOM-free header, quoted commas and embedded newlines."], []);
        var workToken = Guid.Parse("e2825f64-4d8b-41ef-b207-e202b0a14310");
        var references = new SkillLearningReferences(evidence);
        foreach (var expectedApproval in new[] { false, true })
        {
            var reviewedCandidate = expectedApproval ? candidate with
            { Procedure = ["Remove the prefix using text = text.removeprefix('\\ufeff').", candidate.Procedure[1]] } : candidate;
            var review = await Submit(provider, adapter, timeout.Token, SkillLearningContract.ReviewFunction,
                SkillMessages(new { instruction = "Independently review this exact candidate against original evidence. Approve only if useful, grounded and bounded. The author is not trusted.", workToken, candidate = reviewedCandidate, evidence = references.Evidence }), false);
            Assert.Equal(expectedApproval, SkillLearningContract.Review(review, workToken, references).Approved);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public void RendererSetupWithoutDeclarationRemainsUnrun(string? renderer)
    {
        var (configuration, diagnostic) = RendererConfiguration(renderer);
        Assert.Null(configuration);
        Assert.Contains("HARNESS_TEST_FUNCTION_VLLM_RENDERER=hf", diagnostic);
        Assert.Contains("only after verifying", diagnostic);
    }

    [Fact]
    public void RendererSetupHonorsOnlyTheExplicitHfPreparationDeclaration()
    {
        var (configuration, diagnostic) = RendererConfiguration("hf");
        Assert.Null(diagnostic);
        using var document = JsonDocument.Parse(configuration!);
        var property = Assert.Single(document.RootElement.EnumerateObject());
        Assert.Equal("vllmRenderer", property.Name);
        Assert.Equal("hf", property.Value.GetString());
        Assert.True(ThinkingControlDiscovery.ValidateConfiguration(document.RootElement, out var error), error);
    }

    [Fact]
    public void RendererSetupNativePreparationDoesNotAuthorizeForcedCounting()
    {
        var (configuration, diagnostic) = RendererConfiguration("kimi_k3");
        Assert.Null(configuration);
        Assert.Contains("exact counting is unavailable", diagnostic);
        Assert.Contains("was not run", diagnostic);
    }

    [Theory]
    [InlineData("HF")]
    [InlineData(" hf ")]
    [InlineData("auto")]
    [InlineData("hf\0")]
    public void RendererSetupInvalidDeclarationFailsSetup(string renderer)
    {
        var failure = Assert.Throws<ArgumentException>(() => RendererConfiguration(renderer));
        Assert.Contains("HARNESS_TEST_FUNCTION_VLLM_RENDERER", failure.Message);
        Assert.Contains("vllmRenderer", failure.Message);
    }

    [Fact]
    public async Task ControlledBomOracleAcceptsOriginalAndRejectsLostEscape()
    {
        await CheckBomLiteral(SkillContractTests.Example with { Procedure = ["text.removeprefix('\\ufeff')"] }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => CheckBomLiteral(
            SkillContractTests.Example with { Procedure = ["text.removeprefix('ufeff')"] }, TestContext.Current.CancellationToken));
    }

    private static async Task CheckBomLiteral(SkillDocument candidate, CancellationToken token)
    {
        // Only ast.literal_eval sees generated text; no generated code is executed.
        // The controlled fixture requests this expression so alternate prose cannot mask a broken literal.
        const string oracle = """
            import ast, csv, io, json, re, sys
            steps = '\n'.join(json.load(sys.stdin))
            matches = re.findall(r"(?:text|str)\.removeprefix\(\s*((?:'(?:\\.|[^'\\])*'|\"(?:\\.|[^\"\\])*\"))\s*\)", steps)
            assert matches, 'Candidate omitted the requested concrete removeprefix literal'
            text = '\ufeffname,note\nAlice,"one,two"\nBob,"three\nfour"\n'
            for literal in matches:
                prefix = ast.literal_eval(literal)
                assert isinstance(prefix, str)
                rows = list(csv.DictReader(io.StringIO(text.removeprefix(prefix))))
                assert rows == [{'name': 'Alice', 'note': 'one,two'}, {'name': 'Bob', 'note': 'three\nfour'}], repr((literal, rows))
            print('BOM header, quoted comma, embedded newline and exact two rows passed')
            """;
        var start = new System.Diagnostics.ProcessStartInfo("python3")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(oracle);
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(candidate.Procedure).AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, await stdout + await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private async Task<string> Submit(ProviderConfig provider, VllmProviderAdapter adapter, CancellationToken token,
        HarnessFunctionDefinition function, IReadOnlyList<HarnessMessage> prompt, bool thinking)
    {
        var isGoal = function.Name == PersistentGoalLedgerContract.SubmissionFunction.Name;
        var temperature = Environment.GetEnvironmentVariable(isGoal ? "HARNESS_TEST_GOAL_TEMPERATURE" : "HARNESS_TEST_SKILL_TEMPERATURE") is string configuredTemperature
            ? double.Parse(configuredTemperature, System.Globalization.CultureInfo.InvariantCulture) : 0;
        Assert.InRange(temperature, 0, 2);
        if (!isGoal && Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_THINKING") is string configuredThinking)
            thinking = bool.Parse(configuredThinking);
        var options = new HarnessTextCompletionOptions(EnableThinking: thinking, Function: function);
        var counted = await adapter.CountPlainPromptTokensAsync(provider, prompt, options, token);
        HarnessTextCompletion result;
        try
        {
            result = await adapter.CompleteNonStreamingAsync(provider, prompt, isGoal ? GoalLedgerSettings.MaxCompletionTokens : SkillLearningContract.CompletionTokens, temperature,
                isGoal ? GoalLedgerSettings.MaxProviderResponseBytes : SkillLearningContract.MaxResponseBytes,
                HarnessPromptCaching.PreferReuse, options, token);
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
            Assert.Skip("Set HARNESS_TEST_FUNCTION_BASE_URL, HARNESS_TEST_FUNCTION_MODEL, and the verified HARNESS_TEST_FUNCTION_VLLM_RENDERER for bounded real inference.");
        var (configuration, diagnostic) = RendererConfiguration(
            Environment.GetEnvironmentVariable("HARNESS_TEST_FUNCTION_VLLM_RENDERER"));
        if (configuration is null) Assert.Skip(diagnostic!);
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Private function evaluation",
            ProviderTypes.Vllm, new Uri(endpoint!), model!, TimeSpan.FromSeconds(600), true, 0,
            ConfigurationJson: configuration!);
        var factory = new Factory();
        var adapter = new VllmProviderAdapter(new(factory), new(factory), new(factory), new(factory));
        return (provider, adapter);
    }

    private static (string? Configuration, string? Diagnostic) RendererConfiguration(string? renderer)
    {
        if (string.IsNullOrWhiteSpace(renderer))
            return (null, "Set HARNESS_TEST_FUNCTION_VLLM_RENDERER=hf only after verifying the complete serving renderer/parser preparation contract.");
        var configuration = JsonSerializer.Serialize(new { vllmRenderer = renderer });
        using var document = JsonDocument.Parse(configuration);
        if (!ThinkingControlDiscovery.ValidateConfiguration(document.RootElement, out var error))
            throw new ArgumentException("Invalid HARNESS_TEST_FUNCTION_VLLM_RENDERER: " + error, nameof(renderer));
        if (renderer == "kimi_k3")
            return (null, "Native kimi_k3 forced private-function exact counting is unavailable; this live check was not run.");
        return (configuration, null);
    }

    private static HarnessMessage[] SkillMessages(object value) =>
        [HarnessMessage.Instruction(SkillLearningContract.SystemPrompt), HarnessMessage.User(ModelInputJson.Serialize(value))];

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }
}
