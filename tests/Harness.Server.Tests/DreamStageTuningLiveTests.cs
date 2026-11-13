using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in prompt-tuning harness for Dreaming's four stages (round 15, review/feature-audit-20261111/dream-tuning-r15.md):
// replays one private Dream page as one chunk at one stage against a real TensorFold provider with production's layout
// (DreamMessages: shared contract, page source, stage task), schema, thinking budget, completion allowance, source
// serialization (every stage with each run's tool outline beside its first assistant message) and parser, including
// production's one validation correction. For experiments, HARNESS_TEST_DREAM_CONTRACT_FILE replaces the shared system
// prompt and HARNESS_TEST_DREAM_TASK_FILE the stage's task turn. The output records the exact first request for the cache measurement. No database or production state is used.
// Fixture: {"name","messages":[{"id","conversationId","role","origin","content","createdAt","runId"}],
//   "tools":{"<runId>":[{"name","status","text"}]}}.
public sealed class DreamStageTuningLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReplayOnePageAtOneStage()
    {
        var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_DREAM_FIXTURE");
        var stageText = Environment.GetEnvironmentVariable("HARNESS_TEST_DREAM_STAGE");
        var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_DREAM_OUTPUT");
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        var contractFile = Environment.GetEnvironmentVariable("HARNESS_TEST_DREAM_CONTRACT_FILE");
        var taskFile = Environment.GetEnvironmentVariable("HARNESS_TEST_DREAM_TASK_FILE");
        var stage = int.TryParse(stageText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath) || stage is < 1 or > DreamSkillStage.Stage
            || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_DREAM_FIXTURE, HARNESS_TEST_DREAM_STAGE (1-4), HARNESS_TEST_DREAM_OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
        var token = TestContext.Current.CancellationToken;
        using var fixture = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, token));
        var root = fixture.RootElement;
        var name = root.GetProperty("name").GetString()!;
        IReadOnlyList<MemoryMaintenanceStore.DreamMessage> messages = root.GetProperty("messages").EnumerateArray().Select(message =>
            new MemoryMaintenanceStore.DreamMessage(message.GetProperty("id").GetGuid(), message.GetProperty("conversationId").GetGuid(),
                message.GetProperty("role").GetString()!, message.GetProperty("content").GetString()!, message.GetProperty("createdAt").GetDateTime(),
                message.TryGetProperty("runId", out var run) && run.ValueKind == JsonValueKind.String ? run.GetGuid() : null)
            { Origin = message.GetProperty("origin").GetString()! }).ToArray();
        if (root.TryGetProperty("tools", out var tools))
        {
            // As MemoryMaintenanceCoordinator.WithToolOutlinesAsync: each run's outline beside its first assistant message.
            var outlines = tools.EnumerateObject().ToDictionary(item => Guid.Parse(item.Name), item => DreamSkillStage.Outline(
                item.Value.EnumerateArray().Select(call => (call.GetProperty("name").GetString()!, call.GetProperty("status").GetString()!,
                    call.GetProperty("text").GetString() ?? "")).ToArray()));
            var placed = new HashSet<Guid>();
            messages = messages.Select(message => message.Role == "assistant" && message.RunId is { } runId
                && outlines.TryGetValue(runId, out var outline) && placed.Add(runId) ? message with { Tools = outline } : message).ToArray();
        }
        var contract = string.IsNullOrWhiteSpace(contractFile)
            ? MemoryMaintenanceCoordinator.DreamContract : (await File.ReadAllTextAsync(contractFile, token)).Trim();
        var task = string.IsNullOrWhiteSpace(taskFile)
            ? MemoryMaintenanceCoordinator.DreamTask(stage) : (await File.ReadAllTextAsync(taskFile, token)).Trim();
        // As MemoryMaintenanceCoordinator.DreamMessages, with the experiment's overrides.
        HarnessMessage[] Layout(string source) =>
            [HarnessMessage.Instruction(contract), HarnessMessage.User(source), HarnessMessage.User(task)];

        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
        var provider = new ProviderConfig(Guid.NewGuid(), null, "Dream tuning replay", ProviderTypes.TensorFold, baseUrl!, model!,
            TimeSpan.FromMinutes(20), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
        using var handler = new HttpClientHandler();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(new Factory(handler));
        IProviderPromptMetricsCapability metrics = adapter;
        IProviderTextCompletionCapability completion = adapter;
        var metadata = ProviderResultContract.Validate(await metrics.GetOrchestrationMetadataAsync(provider, token));
        var capacity = Assert.IsType<int>(metadata.Capability.ContextMaximum);
        var countOptions = MemoryMaintenanceCoordinator.DreamOptions(stage);
        var options = countOptions with
        {
            ThinkingTokenBudget = ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, capacity)
        };
        var allowance = ReasoningBudgetPolicy.CompletionAllowance(MemoryMaintenanceCoordinator.MaxDreamCompletionTokens, options.ThinkingTokenBudget);
        var promptLimit = MemoryMaintenanceCoordinator.PromptTokenLimit(capacity, allowance);

        // The whole page is one chunk; a page over the prompt limit keeps its largest fitting message prefix.
        var total = messages.Count;
        string source;
        int promptTokens;
        while (true)
        {
            source = MemoryMaintenanceCoordinator.SerializeDreamSource(messages);
            promptTokens = ProviderResultContract.ValidatePromptTokenCount(await metrics.CountPlainPromptTokensAsync(provider,
                Layout(source), countOptions, token));
            if (promptTokens <= promptLimit && MemoryMaintenanceCoordinator.FitsContentBound(Layout(source))) break;
            Assert.True(messages.Count > 1, "One message does not fit the Dream prompt limit.");
            messages = messages.Take(messages.Count - 1).ToArray();
        }

        var report = new JsonObject
        {
            ["name"] = name,
            ["stage"] = stage,
            ["contractOverride"] = string.IsNullOrWhiteSpace(contractFile) ? null : Path.GetFileName(contractFile),
            ["taskOverride"] = string.IsNullOrWhiteSpace(taskFile) ? null : Path.GetFileName(taskFile),
            ["messages"] = messages.Count,
            ["messagesTruncatedFrom"] = messages.Count < total ? total : null,
            ["promptTokens"] = promptTokens,
            ["completionAllowance"] = allowance,
            ["thinkingBudget"] = options.ThinkingTokenBudget,
            ["schema"] = new JsonObject
            {
                ["name"] = options.JsonSchema!.Name,
                ["schema"] = JsonNode.Parse(options.JsonSchema.Schema.GetRawText())
            },
            ["startedAt"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        List<HarnessMessage> prompt = [.. Layout(source)];
        // The exact first request, for the cache measurement (it replays the stages of one page back to back).
        report["request"] = new JsonArray(new[] { contract, source, task }.Select((text, index) => (JsonNode)new JsonObject
        {
            ["role"] = index == 0 ? "system" : "user",
            ["content"] = text
        }).ToArray());
        var attempts = new JsonArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // Production's DecideDreamChunkAsync: one generation, and on an invalid decision one correction against the same chunk.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var attemptWatch = System.Diagnostics.Stopwatch.StartNew();
            var result = await completion.CompleteNonStreamingAsync(provider, prompt, allowance, 0,
                HarnessProviderLimits.MaxProviderResponseBytes, HarnessPromptCaching.NoReuse, options, token);
            var entry = new JsonObject
            {
                ["completionTokens"] = result.Usage?.CompletionTokens,
                ["seconds"] = Math.Round(attemptWatch.Elapsed.TotalSeconds, 1),
                ["finish"] = result.FinishReason.ToString()
            };
            attempts.Add(entry);
            string? content = null;
            try
            {
                content = MemoryCuratorWorker.ReadCompletionContent(
                    ProviderResultContract.ValidateTextCompletion(result, MemoryMaintenanceCoordinator.MaxResponseBytes));
                entry["content"] = content;
                if (stage == DreamSkillStage.Stage)
                    report["signals"] = new JsonArray(DreamSkillStage.Parse(content, messages).Select(signal => (JsonNode)new JsonObject
                    {
                        ["kind"] = signal.Kind,
                        ["note"] = signal.Note,
                        ["evidence"] = Handles(signal.EvidenceMessageIds, messages)
                    }).ToArray());
                else
                    report["edits"] = new JsonArray(MemoryMaintenanceCoordinator.ParseDreamDecision(content, messages).Select(edit => (JsonNode)new JsonObject
                    {
                        ["action"] = edit.Action.ToContractValue(),
                        ["content"] = edit.Content,
                        ["evidence"] = Handles(edit.EvidenceMessageIds, messages)
                    }).ToArray());
                entry["valid"] = true;
                break;
            }
            catch (ProviderProtocolException exception)
            {
                entry["valid"] = false;
                entry["error"] = MaintenanceFailureDiagnostics.Describe(exception);
                if (content is null) break;
                prompt.Add(HarnessMessage.Assistant(content));
                prompt.Add(HarnessMessage.User(JsonSerializer.Serialize(new
                {
                    origin = "harness_dream_validation",
                    applied = false,
                    error = TextBounds.BoundDiagnostic(exception.Message, 1500),
                    instruction = stage == DreamSkillStage.Stage ? DreamSkillStage.CorrectionInstruction : MemoryMaintenanceCoordinator.DreamCorrectionInstruction
                })));
            }
        }
        report["attempts"] = attempts;
        report["valid"] = report.ContainsKey(stage == DreamSkillStage.Stage ? "signals" : "edits");
        report["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
        report["completionTokens"] = attempts.Sum(item => item!["completionTokens"]?.GetValue<int>() ?? 0);
        Directory.CreateDirectory(outputPath);
        await File.WriteAllTextAsync(Path.Combine(outputPath, string.Create(CultureInfo.InvariantCulture, $"{name}.s{stage}.json")),
            report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), token);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{attempts.Count} calls, dream {name} stage {stage}, valid {report["valid"]}"));
    }

    private static JsonArray Handles(IEnumerable<Guid> ids, IReadOnlyList<MemoryMaintenanceStore.DreamMessage> messages) =>
        new(ids.Select(id => (JsonNode)MemoryMaintenanceCoordinator.DreamHandle(messages.ToList().FindIndex(message => message.Id == id))).ToArray());

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
