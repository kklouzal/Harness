using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in quality guard for Dreaming's skillSignals (round 14): replays one private stage-2 Dream chunk against a real
// TensorFold provider twice, with the prompt, schema, thinking budget and parser production uses for an owner without skill
// learning ("before", byte for byte the prompt and source of the previous release) and with it ("after": the skill variant
// with Core's skill hints), and records edits, signals, validity and token use. No database or production state is used.
// Fixture: {"name","messages":[{"id","conversationId","role","origin","content","createdAt","runId"}],
//   "runs":{"<runId>":[{"kind","name","status","text"}]}}.
public sealed class DreamSkillSignalsLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReplayAStageTwoChunkWithAndWithoutSkillSignals()
    {
        var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_INPUT");
        var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_SKILL_EVAL_OUTPUT");
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath)
            || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_MEMORY_REPLAY_INPUT, HARNESS_TEST_SKILL_EVAL_OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
        var token = TestContext.Current.CancellationToken;
        using var fixture = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, token));
        var root = fixture.RootElement;
        var messages = root.GetProperty("messages").EnumerateArray().Select(message =>
            new MemoryMaintenanceStore.DreamMessage(message.GetProperty("id").GetGuid(), message.GetProperty("conversationId").GetGuid(),
                message.GetProperty("role").GetString()!, message.GetProperty("content").GetString()!, message.GetProperty("createdAt").GetDateTime(),
                message.TryGetProperty("runId", out var run) && run.ValueKind == JsonValueKind.String ? run.GetGuid() : null)
            { Origin = message.GetProperty("origin").GetString()! }).ToArray();
        var hints = root.GetProperty("runs").EnumerateObject()
            .Select(item => (Run: Guid.Parse(item.Name), Hints: SkillSignals.Hints(item.Value.EnumerateArray().Select(signal => new SkillWindowSignal(
                signal.GetProperty("kind").GetString()!, signal.GetProperty("name").GetString(), signal.GetProperty("status").GetString(),
                signal.GetProperty("text").GetString() ?? "")).ToArray())))
            .Where(item => item.Hints.Length > 0).ToDictionary(item => item.Run, item => item.Hints);

        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Dream replay", ProviderTypes.TensorFold, baseUrl!, model!,
            TimeSpan.FromMinutes(20), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
        using var handler = new HttpClientHandler();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(new Factory(handler));
        IProviderPromptMetricsCapability metrics = adapter;
        IProviderTextCompletionCapability completion = adapter;
        var metadata = ProviderResultContract.Validate(await metrics.GetOrchestrationMetadataAsync(provider, token));
        var capacity = Assert.IsType<int>(metadata.Capability.ContextMaximum);
        var budget = ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, capacity);
        var allowance = ReasoningBudgetPolicy.CompletionAllowance(MemoryMaintenanceCoordinator.MaxDreamCompletionTokens, budget);
        var report = new JsonObject { ["name"] = root.GetProperty("name").GetString(), ["messages"] = messages.Length, ["hintRanges"] = hints.Count };
        foreach (var variant in new[] { "before", "after" })
        {
            var skills = variant == "after";
            var system = skills ? MemoryMaintenanceCoordinator.DreamStageTwoSkillSystemPrompt : MemoryMaintenanceCoordinator.DreamStageTwoSystemPrompt;
            var source = MemoryMaintenanceCoordinator.SerializeDreamSource(messages, 2, skills ? hints : null);
            var options = new HarnessTextCompletionOptions(EnableThinking: true,
                JsonSchema: skills ? MemoryCompletionSchemas.DreamWithSkillSignals : MemoryCompletionSchemas.Dream, ThinkingTokenBudget: budget);
            HarnessMessage[] prompt = [HarnessMessage.Instruction(system), HarnessMessage.User(source)];
            var promptTokens = await metrics.CountPlainPromptTokensAsync(provider, prompt, options, token);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await completion.CompleteNonStreamingAsync(provider, prompt, allowance, 0,
                HarnessProviderLimits.MaxProviderResponseBytes, HarnessPromptCaching.NoReuse, options, token);
            var entry = new JsonObject
            {
                ["promptTokens"] = promptTokens,
                ["completionTokens"] = result.Usage?.CompletionTokens,
                ["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1),
                ["finish"] = result.FinishReason.ToString()
            };
            try
            {
                var content = MemoryCuratorWorker.ReadCompletionContent(ProviderResultContract.ValidateTextCompletion(result, MemoryMaintenanceCoordinator.MaxResponseBytes));
                var edits = MemoryMaintenanceCoordinator.ParseDreamDecision(content, messages, skills);
                entry["valid"] = true;
                entry["edits"] = new JsonArray(edits.Select(edit => (JsonNode)new JsonObject
                {
                    ["action"] = edit.Action.ToContractValue(),
                    ["content"] = edit.Content,
                    ["evidence"] = new JsonArray(edit.EvidenceMessageIds.Select(id => (JsonNode)("m" + (Array.FindIndex(messages, message => message.Id == id) + 1).ToString(CultureInfo.InvariantCulture))!).ToArray())
                }).ToArray());
                if (skills)
                {
                    entry["skillSignals"] = JsonNode.Parse(content)!["skillSignals"]?.DeepClone();
                    entry["validSignals"] = MemoryMaintenanceCoordinator.ParseDreamSkillSignals(content, messages).Count;
                }
            }
            catch (ProviderProtocolException exception)
            {
                entry["valid"] = false;
                entry["error"] = MaintenanceFailureDiagnostics.Describe(exception);
            }
            report[variant] = entry;
        }
        Directory.CreateDirectory(outputPath);
        await File.WriteAllTextAsync(Path.Combine(outputPath, root.GetProperty("name").GetString() + ".json"),
            report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), token);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"2 calls, dream {report["name"]}"));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
