using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in diagnostic replay. Inputs and complete provider captures stay in the
// caller's private artifact directory; no database or production state is used.
public sealed partial class MemoryRemediationLiveTests(ITestOutputHelper output)
{
    private static readonly HarnessFunctionDefinition CorrectionFunction = BuildDreamCorrectionFunction();

    private static HarnessFunctionDefinition BuildDreamCorrectionFunction()
    {
        // Correct one rejected decision with a native submission. The existing
        // parser still checks exact admitted identity, uniqueness and authority.
        var schema = System.Text.Json.Nodes.JsonNode.Parse(MemoryCompletionSchemas.Dream.Schema.GetRawText())!;
        schema["properties"]!["edits"]!["items"]!["properties"]!["evidenceMessageIds"]!["items"]!["pattern"] = "^m[1-9][0-9]*$";
        return ProviderFunctionSchema.Create("submit_dream_decision",
            "Submit the complete corrected durable memory decision grounded in the supplied transcript. Cite separate message handles, one per evidenceMessageIds string; never join handles into one string.",
            JsonSerializer.SerializeToElement(schema));
    }

    [Fact]
    public async Task ReplayCapturedMemoryInputThroughTheRealProviderAndValidators()
    {
        var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_INPUT");
        var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_OUTPUT");
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath)
            || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set private MEMORY_REPLAY_INPUT/OUTPUT and TENSORFOLD_BASE_URL/MODEL under HARNESS_TEST_ for an explicitly requested generation replay.");

        Assert.True(Path.IsPathFullyQualified(inputPath) && Path.IsPathFullyQualified(outputPath));
        // The private fixture includes base64 attachment bytes before production projection.
        Assert.InRange(new FileInfo(inputPath).Length, 1, 4L * HarnessProviderLimits.MaxAggregateContextContentBytes);
        var replayCase = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_CASE") ?? "curator";
        Assert.Contains(replayCase, new[] { "curator", "dream", "review" });
        var repeats = ReadBoundedInteger("HARNESS_TEST_MEMORY_REPLAY_REPEATS", 1, 1, 3);
        var requireValid = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_EXPECT_VALID") == "true";
        var directory = Path.Combine(outputPath, DateTime.UtcNow.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var inputBytes = await File.ReadAllBytesAsync(inputPath, TestContext.Current.CancellationToken);
        using var input = JsonDocument.Parse(inputBytes);
        await File.WriteAllTextAsync(Path.Combine(directory, "provenance.json"), JsonSerializer.Serialize(new
        {
            inputSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(inputBytes)),
            serverAssemblyId = typeof(MemoryMaintenanceCoordinator).Assembly.ManifestModule.ModuleVersionId,
            replayCase,
            repeats,
            capturedAt = DateTime.UtcNow
        }), TestContext.Current.CancellationToken);
        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Private memory diagnostic replay",
            ProviderTypes.TensorFold, baseUrl!, model!, TimeSpan.FromMinutes(15), true, 0,
            ConfigurationJson: ThinkingTestConfiguration.Boolean);
        var results = new List<object>();
        var failures = 0;
        for (var repeat = 0; repeat < repeats; repeat++)
        {
            var maximumGenerations = replayCase == "curator"
                && Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_WITH_REVIEW") == "true" ? 4 : 1;
            using var factory = new CaptureFactory(directory, repeat, baseUrl!, maximumGenerations);
            var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory);
            var catalog = new ProviderAdapterCatalog([adapter]);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var elapsed = Stopwatch.StartNew();
            string? error = null;
            object? detail = null;
            try
            {
                detail = replayCase == "curator"
                    ? await ReplayCuratorAsync(input.RootElement.GetProperty("curator"), catalog, provider,
                        Path.Combine(directory, $"{repeat:D2}-materialized-decision.json"), deadline.Token)
                    : replayCase == "review"
                        ? await ReplayReviewAsync(input.RootElement, adapter, provider, deadline.Token)
                        : await ReplayDreamAsync(input.RootElement, adapter, provider, deadline.Token);
            }
            catch (Exception exception) when (exception is ProviderProtocolException or WikiEditorialException
                or MemoryCurationDeferredException or ProviderContextUnavailableException)
            {
                failures++;
                error = MaintenanceFailureDiagnostics.Describe(exception);
            }
            elapsed.Stop();
            var result = new
            {
                replayCase,
                repeat,
                elapsedSeconds = elapsed.Elapsed.TotalSeconds,
                generations = factory.Generations,
                valid = error is null,
                error,
                detail
            };
            results.Add(result);
            await File.WriteAllTextAsync(Path.Combine(directory, "results.json"),
                JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }),
                TestContext.Current.CancellationToken);
            output.WriteLine(JsonSerializer.Serialize(result));
            Assert.InRange(factory.Generations, 0, maximumGenerations);
        }
        output.WriteLine("Diagnostic artifacts: {0}; failures={1}. A diagnostic run without EXPECT_VALID=true does not certify provider output quality.", directory, failures);
        if (requireValid) Assert.Equal(0, failures);
    }

    private static async Task<object> ReplayCuratorAsync(JsonElement source, ProviderAdapterCatalog catalog,
        ProviderConfig provider, string materializedDecisionPath, CancellationToken token)
    {
        var pages = source.GetProperty("existingPages").EnumerateArray().Select(page =>
            new MemoryWikiStore.WikiPage(page.GetProperty("id").GetGuid(), page.GetProperty("path").GetString()!,
                page.GetProperty("title").GetString()!, page.GetProperty("markdown").GetString()!,
                page.GetProperty("updatedAt").GetDateTime(), page.GetProperty("updatedAt").GetDateTime())).ToArray();
        var selected = MemoryCuratorWorker.SelectContextPages(pages);
        Assert.Equal(pages.Length, selected.Count);
        var requests = source.GetProperty("editRequests").EnumerateArray().Select(request =>
            new MemoryEditQueue.MemoryEditRequest(request.GetProperty("id").GetGuid(), provider.OwnerUserId, Guid.Empty,
                request.GetProperty("action").GetString() switch
                {
                    "remember" => MemoryEditAction.Remember,
                    "revise" => MemoryEditAction.Revise,
                    "forget" => MemoryEditAction.Forget,
                    _ => throw new InvalidDataException("Unknown replay edit action.")
                }, request.GetProperty("content").GetString()!, 0, DateTime.UtcNow,
                request.GetProperty("effectiveAt").GetDateTime(), Guid.Empty,
                request.GetProperty("origin").GetString() == "dream" ? MemoryEditOrigin.Dream : MemoryEditOrigin.Explicit,
                request.GetProperty("effectiveAt").GetDateTime(),
                request.GetProperty("evidenceMessageIds").EnumerateArray().Select(id => id.GetGuid()).ToArray())).ToArray();
        Assert.InRange(requests.Length, 1, MemoryCuratorWorker.BatchSize);
        var allowReplacement = requests.Any(request => request.Action is MemoryEditAction.Revise or MemoryEditAction.Forget);
        var replaySource = System.Text.Json.Nodes.JsonNode.Parse(source.GetRawText())!.AsObject();
        replaySource["editMode"] = allowReplacement ? "revision" : "additions_only";
        var withReview = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_WITH_REVIEW") == "true";
        var history = new List<HarnessMessage>();
        for (var attempt = 0; attempt < (withReview ? 2 : 1); attempt++)
        {
            replaySource["remainingRepairs"] = 1 - attempt;
            string content;
            if (Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_RESPONSE") is { Length: > 0 } responsePath)
            {
                Assert.False(withReview);
                Assert.True(Path.IsPathFullyQualified(responsePath));
                Assert.InRange(new FileInfo(responsePath).Length, 1, MemoryCuratorWorker.MaxResponseBytes);
                using var response = JsonDocument.Parse(await File.ReadAllTextAsync(responsePath, token));
                content = MemoryCuratorWorker.ReadCompletionContent(ProviderResultContract.ValidateTextCompletion(
                    OpenAiNonStreamingCompletionParser.Parse(response.RootElement, "TensorFold"),
                    MemoryCuratorWorker.MaxResponseBytes));
            }
            else
                content = await MemoryCuratorWorker.CompleteAsync(catalog, provider, replaySource.ToJsonString(), token,
                    feedback: history, completionTokens: MemoryCuratorWorker.CompletionReserve(requests, selected),
                    allowReplacement: allowReplacement, requestIds: requests.Select(request => request.Id).ToArray());
            try
            {
                var proof = pages.Select(page => new MemoryEditQueue.ContextPage(page.Path, page.Id, page.UpdatedAt)).ToArray();
                var decision = MemoryCuratorWorker.ParseDecision(content, selected, allowReplacement: allowReplacement);
                var memories = source.GetProperty("existingMemories").EnumerateArray().Select(memory =>
                    new MemoryEditQueue.ContextMemory(memory.GetProperty("id").GetGuid(), memory.GetProperty("content").GetString()!)).ToArray();
                MemoryWikiEditorial.ValidateSuppressions(requests, decision.SuppressedMemoryIds, memories);
                MemoryWikiEditorial.ValidateOutcomes(requests, decision, proof);
                Assert.Empty(decision.LoadPageIds);
                if (withReview && !allowReplacement && decision.Operations.Count > 0)
                {
                    var reviewSource = MemoryCuratorWorker.BuildSemanticReviewSource(replaySource, decision, selected);
                    var assessment = await MemoryCuratorSemanticReview.AssessAsync(catalog, provider, reviewSource,
                        decision.Operations.Count, HarnessPromptCaching.NoReuse, token);
                    if (!assessment.Approved)
                        throw new WikiEditorialException(assessment.Issues.Select(issue => new WikiLintIssue(
                            "wiki_semantic_" + issue.Code, decision.Operations[issue.OperationIndex].Path,
                            MemoryCuratorSemanticReview.FeedbackFor(issue.Code), true)).ToArray());
                }
                await File.WriteAllTextAsync(materializedDecisionPath, JsonSerializer.Serialize(decision,
                    new JsonSerializerOptions { WriteIndented = true }), token);
                return new
                {
                    operations = decision.Operations.Count,
                    outcomes = decision.Outcomes.Count,
                    proposalAttempts = attempt + 1,
                    reviewed = withReview,
                    contentBytes = Encoding.UTF8.GetByteCount(content)
                };
            }
            catch (Exception exception) when (withReview && attempt == 0
                && exception is WikiEditorialException or ProviderProtocolException)
            {
                history.Clear();
                history.Add(HarnessMessage.Assistant(content));
                history.Add(HarnessMessage.User(JsonSerializer.Serialize(new
                {
                    origin = "harness_curator_validation",
                    applied = false,
                    error = TextBounds.BoundDiagnostic(exception.Message, 3500),
                    instruction = MemoryCuratorWorker.CorrectionInstruction
                })));
            }
        }
        throw new InvalidOperationException("Bounded curator replay did not return a terminal decision.");
    }

    private static async Task<object> ReplayDreamAsync(JsonElement input, TensorFoldProviderAdapter adapter,
        ProviderConfig provider, CancellationToken token)
    {
        var stage = input.GetProperty("dreamStage").GetInt32();
        var messages = input.GetProperty("dreamMessages").EnumerateArray().Select(message =>
            new MemoryMaintenanceStore.DreamMessage(message.GetProperty("id").GetGuid(),
                message.GetProperty("conversationId").GetGuid(), message.GetProperty("role").GetString()!,
                ProjectAttachments(input, message), message.GetProperty("createdAt").GetDateTime(),
                message.TryGetProperty("runId", out var run) && run.ValueKind != JsonValueKind.Null ? run.GetGuid() : null)
            { Origin = message.GetProperty("origin").GetString()! }).ToArray();
        Assert.InRange(messages.Length, 1, MemoryMaintenanceCoordinator.MaxDreamPageMessages);
        var corpusMessages = messages.Length;
        var selectedMessages = ReadBoundedInteger("HARNESS_TEST_MEMORY_REPLAY_MAX_MESSAGES",
            messages.Length, 1, MemoryMaintenanceCoordinator.MaxDreamPageMessages);
        var retained = MemoryMaintenanceCoordinator.PreserveCompleteTurnBoundary(messages,
            Math.Min(selectedMessages, messages.Length));
        messages = messages.Take(retained).ToArray();
        var system = stage switch
        {
            1 => MemoryMaintenanceCoordinator.DreamSystemPrompt,
            2 => MemoryMaintenanceCoordinator.DreamStageTwoSystemPrompt,
            3 => MemoryMaintenanceCoordinator.DreamStageThreeSystemPrompt,
            _ => throw new InvalidDataException("Unknown replay Dream stage.")
        };
        var source = JsonSerializer.Serialize(new
        {
            reviewStage = stage,
            messages = messages.Select((message, index) => new
            {
                id = "m" + (index + 1).ToString(CultureInfo.InvariantCulture),
                role = message.Role,
                origin = message.Origin,
                createdAt = MemoryCuratorWorker.CanonicalTimestamp(message.CreatedAt),
                content = message.Content
            })
        });
        IProviderPromptMetricsCapability metrics = adapter;
        var metadata = ProviderResultContract.Validate(await metrics.GetOrchestrationMetadataAsync(provider, token));
        Assert.Equal(ProviderCompatibilityState.Compatible, metadata.Compatibility.State);
        var capacity = Assert.IsType<int>(metadata.Capability.ContextMaximum);
        var budget = ReadBoundedInteger("HARNESS_TEST_MEMORY_REPLAY_THINKING_BUDGET",
            ReasoningBudgetPolicy.For(HarnessReasoningWorkload.MemoryMaintenance, capacity), 0, 16384);
        var schema = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_SCHEMA") == "true";
        var function = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_FUNCTION") == "true";
        var correction = Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_CORRECTION") == "true";
        Assert.False(schema && (function || correction));
        var submission = correction ? CorrectionFunction
            : function ? ProviderFunctionSchema.Create("submit_dream_decision",
            "Submit the complete durable memory decision grounded in the supplied transcript, or edits:[] when unsupported.",
            MemoryCompletionSchemas.Dream.Schema) : null;
        var options = new HarnessTextCompletionOptions(EnableThinking: budget != 0,
            JsonSchema: schema ? MemoryCompletionSchemas.Dream : null, ThinkingTokenBudget: budget, Function: submission);
        HarnessMessage[] prompt = [HarnessMessage.Instruction(system), HarnessMessage.User(source)];
        if (Environment.GetEnvironmentVariable("HARNESS_TEST_MEMORY_REPLAY_FEEDBACK") is { Length: > 0 } feedbackPath)
        {
            Assert.True(Path.IsPathFullyQualified(feedbackPath));
            Assert.InRange(new FileInfo(feedbackPath).Length, 1, MemoryCuratorWorker.MaxResponseBytes * 2L);
            using var feedback = JsonDocument.Parse(await File.ReadAllTextAsync(feedbackPath, token));
            var rejected = feedback.RootElement.TryGetProperty("response", out var response)
                ? MemoryMaintenanceCoordinator.UnfenceJson(MemoryCuratorWorker.ReadCompletionContent(
                    ProviderResultContract.ValidateTextCompletion(
                        OpenAiNonStreamingCompletionParser.Parse(response, "TensorFold", normalizeMarkup: true),
                        MemoryMaintenanceCoordinator.MaxResponseBytes)))
                : feedback.RootElement.GetProperty("content").GetString()!;
            prompt = [.. prompt, HarnessMessage.Assistant(rejected),
                HarnessMessage.User(JsonSerializer.Serialize(new
                {
                    origin = "harness_dream_validation",
                    applied = false,
                    error = TextBounds.BoundDiagnostic(feedback.RootElement.GetProperty("error").GetString()!, 1500),
                    instruction = MemoryMaintenanceCoordinator.DreamCorrectionInstruction
                }))];
        }
        var promptTokens = ProviderResultContract.ValidatePromptTokenCount(
            await metrics.CountPlainPromptTokensAsync(provider, prompt, options, token));
        var allowance = ReasoningBudgetPolicy.CompletionAllowance(MemoryMaintenanceCoordinator.MaxDreamCompletionTokens, budget);
        Assert.True((long)promptTokens + allowance <= capacity);
        IProviderTextCompletionCapability completionAdapter = adapter;
        var completion = await completionAdapter.CompleteNonStreamingAsync(provider, prompt, allowance, 0,
            HarnessProviderLimits.MaxProviderResponseBytes, HarnessPromptCaching.NoReuse, options, token);
        ProviderResultContract.ValidateTextCompletion(completion, MemoryMaintenanceCoordinator.MaxResponseBytes);
        var content = MemoryCuratorWorker.ReadCompletionContent(completion);
        var edits = MemoryMaintenanceCoordinator.ParseDreamDecision(schema ? content : MemoryMaintenanceCoordinator.UnfenceJson(content), messages);
        return new
        {
            stage,
            corpusMessages,
            messages = messages.Length,
            budget,
            schema,
            promptTokens,
            allowance,
            function,
            edits = edits.Count,
            contentBytes = Encoding.UTF8.GetByteCount(content),
            completion.Usage
        };
    }

    private static string ProjectAttachments(JsonElement input, JsonElement message)
    {
        var attachments = input.TryGetProperty("attachments", out var values)
            ? values.EnumerateArray().Where(item => item.GetProperty("messageId").GetGuid() == message.GetProperty("id").GetGuid())
                .Select(item => new AttachmentIndexSource(item.GetProperty("fileName").GetString()!,
                    item.GetProperty("kind").GetString()!,
                    item.GetProperty("mediaType").ValueKind == JsonValueKind.Null ? null : item.GetProperty("mediaType").GetString(),
                    item.GetProperty("byteLength").GetInt64(), item.GetProperty("sha256").GetString()!,
                    item.GetProperty("textPrefix").ValueKind == JsonValueKind.Null ? null : Convert.FromBase64String(item.GetProperty("textPrefix").GetString()!),
                    item.GetProperty("textPrefixTruncated").GetBoolean())).ToArray()
            : [];
        return AttachmentIndexProjection.Build(message.GetProperty("content").GetString()!, attachments);
    }

    private static int ReadBoundedInteger(string name, int fallback, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (value is null) return fallback;
        Assert.True(int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed), name);
        Assert.InRange(parsed, minimum, maximum);
        return parsed;
    }

    private sealed class CaptureFactory(string directory, int repeat, Uri endpoint, int maximumGenerations = 1) : IHttpClientFactory, IDisposable
    {
        private readonly CaptureHandler handler = new(directory, repeat, endpoint, maximumGenerations);
        internal int Generations => handler.Generations;
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        { Timeout = Timeout.InfiniteTimeSpan };
        public void Dispose() => handler.Dispose();
    }

    private sealed class CaptureHandler(string directory, int repeat, Uri endpoint, int maximumGenerations)
        : DelegatingHandler(new HttpClientHandler())
    {
        private int sequence;
        internal int Generations { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(endpoint.Scheme, request.RequestUri!.Scheme);
            Assert.Equal(endpoint.Authority, request.RequestUri.Authority);
            var prefix = Path.Combine(directory, $"{repeat:D2}-{sequence++:D3}");
            if (request.Content is not null)
            {
                await request.Content.LoadIntoBufferAsync(HarnessProviderLimits.MaxProviderRequestBytes, token);
                var bytes = await request.Content.ReadAsByteArrayAsync(token);
                if (request.RequestUri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    using var body = JsonDocument.Parse(bytes);
                    Assert.Equal("background", body.RootElement.GetProperty("priority").GetString());
                    Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
                    Assert.InRange(++Generations, 1, maximumGenerations);
                }
                await File.WriteAllBytesAsync(prefix + "-request.json", bytes, token);
            }
            var response = await base.SendAsync(request, token);
            try
            {
                var responseLimit = request.RequestUri.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal)
                    ? OpenAiCompatibleContextService.MaxContextMeasurementResponseBytes
                    : HarnessProviderLimits.MaxProviderResponseBytes;
                await response.Content.LoadIntoBufferAsync(responseLimit, token);
                await File.WriteAllBytesAsync(prefix + "-response.json", await response.Content.ReadAsByteArrayAsync(token), token);
                await File.WriteAllTextAsync(prefix + "-metadata.json", JsonSerializer.Serialize(new
                { method = request.Method.Method, path = request.RequestUri.AbsolutePath, status = (int)response.StatusCode }), token);
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }
}
