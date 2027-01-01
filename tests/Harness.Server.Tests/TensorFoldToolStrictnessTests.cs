using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TensorFoldToolStrictnessTests
{
    // Audited execution contracts, not automatic relaxation for a schema keyword.
    // A future caller may require strict even when the producer must refuse it.
    private static readonly HashSet<string> RuntimeValidated =
    [
        "exec", "playwright_page", "playwright_act", "playwright_inspect", "web_search", "web_fetch", "exec_interactive", "exec_history", "context_compact",
        "file_list", "file_search", "file_read", "file_edit", "file_create", "attach_file", "tts",
        "image_generate", "image_edit", "image_upscale", "video_generate", "media_view", "skill_lookup", "skill_save", "memory_search", "memory_edit", "cron_edit",
        "ledger", "yield_until", "ask_user", "subagent", "team",
        "context_status", "memory_list", "memory_get", "cron_list", "exec_status", "exec_cancel", "cloak_streams"
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualGenerationCountingAndRuntimeProbeCarryTheSameToolPolicy(bool child)
    {
        var factory = new TensorFoldTestHttpClientFactory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/tokenize", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                return body.RootElement.TryGetProperty("return_prompt", out _)
                    ? TensorFoldTestHttpClientFactory.Json("""
                        {"prompt":"HARNESS_TENSORFOLD_SYSTEM_BEGIN HARNESS_TENSORFOLD_SYSTEM_LATE HARNESS_TENSORFOLD_SYSTEM_AFTER_TOOLS"}
                        """)
                    : TensorFoldTestHttpClientFactory.TokenCount(42);
            }
            return TensorFoldTestHttpClientFactory.Sse("""
                data: {"choices":[{"index":0,"delta":{"content":"ready"},"finish_reason":null}]}

                data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

                data: {"choices":[],"usage":{"prompt_tokens":42,"completion_tokens":1,"total_tokens":43}}

                data: [DONE]


                """);
        });
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, discovery);
        var service = TensorFoldContextServiceTests.CreateService(factory, discovery);
        var provider = TensorFoldContextServiceTests.Provider() with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        var tools = child ? HarnessToolCatalog.ChildTools : HarnessToolCatalog.All;
        HarnessMessage[] messages = [HarnessMessage.User("Choose any tools needed for this task.")];
        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider,
            new(messages, provider.Model, Tools: tools, MaxCompletionTokens: 16), TestContext.Current.CancellationToken);
        Assert.Equal("ready", turn.AssistantContent);
        Assert.Equal(42, await service.CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, tools,
            TestContext.Current.CancellationToken));
        Assert.True(await service.ProbeRuntimeSystemMessageAsync(provider, TestContext.Current.CancellationToken));

        var requests = factory.Requests;
        Assert.Equal(3, requests.Count);
        using var generation = JsonDocument.Parse(requests[0].Body!);
        using var counting = JsonDocument.Parse(requests[1].Body!);
        using var probe = JsonDocument.Parse(requests[2].Body!);
        var wire = generation.RootElement.GetProperty("tools");
        Assert.True(JsonElement.DeepEquals(wire, counting.RootElement.GetProperty("tools")));
        AssertTools(tools, wire, tensorFold: true);
        AssertTools(HarnessToolCatalog.All, probe.RootElement.GetProperty("tools"), tensorFold: true);
        foreach (var tool in tools)
        {
            var parent = Assert.Single(ToolAdvertisingTests.Offered, item => item.Name == tool.Name);
            Assert.Equal(parent.RequiresStrictArguments, tool.RequiresStrictArguments);
            Assert.Equal(!RuntimeValidated.Contains(tool.Name), tool.RequiresStrictArguments);
        }
        // One strict tool puts the whole request under a decoder grammar, so no foreground tool may bring it back unnoticed.
        Assert.DoesNotContain(tools, tool => tool.RequiresStrictArguments);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public void OtherProvidersRetainStrictToolsAndExistingFingerprintBytes(string? providerType)
    {
        HarnessMessage[] messages = [HarnessMessage.User("Task")];
        using var payload = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            "model", messages, true, 16, providerType: providerType));
        AssertTools(HarnessToolCatalog.All, payload.RootElement.GetProperty("tools"), tensorFold: false);

        var provider = TensorFoldContextServiceTests.Provider() with { Type = providerType ?? ProviderTypes.LlamaCpp };
        const string scope = "test-scope", prompt = "test-prompt";
        var previousBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            contractVersion = 2,
            provider.Id,
            provider.Type,
            provider.Model,
            provider.ConfigurationJson,
            providerScope = scope,
            systemPrompt = prompt,
            tools = HarnessToolCatalog.All.Select(tool => new { tool.Name, tool.Description, schema = tool.InputSchema })
        });
        Assert.Equal(Convert.ToHexString(SHA256.HashData(previousBytes)).ToLowerInvariant(),
            HarnessToolCatalog.ContinuationFingerprint(provider, scope, prompt));
    }

    [Fact]
    public void ExplicitStrictRequirementsSurviveAndChangeOnlyTensorFoldFingerprints()
    {
        var ordinary = ExecTool.ToolDefinition;
        var enforced = ordinary with { RequiresStrictArguments = true };
        var custom = new HarnessToolDefinition("custom", "Submit an enforced result.", ordinary.InputSchema);
        Assert.True(custom.RequiresStrictArguments);
        using var payload = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model",
            [HarnessMessage.User("Task")], true, 16, tools: [ordinary, enforced with { Name = "enforced" }, custom],
            providerType: ProviderTypes.TensorFold));
        Assert.Equal(new[] { false, true, true }, payload.RootElement.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("strict").GetBoolean()));
        var provider = TensorFoldContextServiceTests.Provider();
        Assert.NotEqual(HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "prompt", [ordinary]),
            HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "prompt", [enforced]));
        provider = provider with { Type = ProviderTypes.Vllm };
        Assert.Equal(HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "prompt", [ordinary]),
            HarnessToolCatalog.ContinuationFingerprint(provider, "scope", "prompt", [enforced]));
    }

    [Fact]
    public void PrivateSubmissionFunctionsAndJsonCompletionsStillRequireEnforcement()
    {
        HarnessFunctionDefinition[] functions = [SkillLearningContract.DiscoveryFunction, SkillLearningWorker.DistillationFunction,
            SkillLearningContract.ReviewFunction, SkillUsageReview.Function];
        foreach (var function in functions)
        {
            using var payload = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest("model",
                [HarnessMessage.User("Stage evidence")], 16, function: function, providerType: ProviderTypes.TensorFold));
            var definition = Assert.Single(payload.RootElement.GetProperty("tools").EnumerateArray()).GetProperty("function");
            Assert.True(definition.GetProperty("strict").GetBoolean());
            Assert.True(JsonElement.DeepEquals(function.Parameters, definition.GetProperty("parameters")));
        }
        HarnessJsonSchema[] schemas = [MemoryCompletionSchemas.Curator, MemoryCompletionSchemas.Dream,
            MemoryCompletionSchemas.Consolidation, MemoryCompletionSchemas.ConsolidationChunk];
        foreach (var schema in schemas)
        {
            using var json = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest("model",
                [HarnessMessage.User("Stage evidence")], 16, jsonSchema: schema, providerType: ProviderTypes.TensorFold));
            var definition = json.RootElement.GetProperty("response_format").GetProperty("json_schema");
            Assert.True(definition.GetProperty("strict").GetBoolean());
            Assert.True(JsonElement.DeepEquals(schema.Schema, definition.GetProperty("schema")));
        }
    }

    [Theory]
    [MemberData(nameof(RuntimeValidatedTools))]
    public void EveryRelaxedToolRejectsOverlongArgumentsThroughActualAdmission(string name, string validJson)
    {
        var tool = Assert.Single(ToolAdvertisingTests.Offered, item => item.Name == name);
        var property = tool.InputSchema.GetProperty("properties").EnumerateObject()
            .First(item => item.Value.TryGetProperty("maxLength", out _));
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(validJson)!;
        arguments[property.Name] = JsonSerializer.SerializeToElement(new string('x', property.Value.GetProperty("maxLength").GetInt32() + 1));
        var rejected = RunWorker.AdmitToolCall(new("test-call", name, JsonSerializer.Serialize(arguments)),
            "TensorFold", ToolAdvertisingTests.Offered);
        Assert.NotNull(rejected.Error);
        Assert.Equal(name, rejected.ExecutedName);
    }

    // The relaxed tools without a string bound: their parsers refuse what their schemas refuse, before any effect.
    [Theory]
    [InlineData("context_status", """{"detail":true}""")]
    [InlineData("cloak_streams", """{"binding_id":"x"}""")]
    [InlineData("memory_list", """{"limit":0}""")]
    [InlineData("memory_list", """{"limit":4,"query":"x"}""")]
    [InlineData("memory_get", "{}")]
    [InlineData("memory_get", """{"id":"memory:not-a-uuid"}""")]
    [InlineData("cron_list", """{"job_id":"not-a-uuid"}""")]
    [InlineData("cron_list", """{"limit":51}""")]
    [InlineData("cron_list", """{"offset":-1}""")]
    [InlineData("exec_status", "{}")]
    [InlineData("exec_status", """{"job_id":"123e4567-e89b-42d3-a456-426614174000","wait_until":"later"}""")]
    [InlineData("exec_status", """{"job_id":"123e4567-e89b-42d3-a456-426614174000","tail_bytes":-1}""")]
    [InlineData("exec_cancel", "{}")]
    [InlineData("exec_cancel", """{"job_id":"not-a-uuid"}""")]
    [InlineData("exec_cancel", """{"job_id":"123e4567-e89b-42d3-a456-426614174000","wait_seconds":1}""")]
    public void EveryRelaxedToolWithoutStringBoundsRejectsInvalidArgumentsThroughActualAdmission(string name, string json)
    {
        var rejected = RunWorker.AdmitToolCall(new("test-call", name, json), "TensorFold", ToolAdvertisingTests.Offered);
        Assert.NotNull(rejected.Error);
        Assert.Equal(name, rejected.ExecutedName);
    }

    [Fact]
    public void RuntimePlaywrightAdmissionRetainsNestedUniquenessChecks()
    {
        var rejected = RunWorker.AdmitToolCall(new("test-call", PlaywrightPageTool.Name,
            """{"action":"click","target":"e1","modifiers":["Shift","Shift"]}"""), "TensorFold", HarnessToolCatalog.All);
        Assert.NotNull(rejected.Error);
        Assert.Contains("duplicate", rejected.Error, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<object[]> RuntimeValidatedTools() => ToolAdvertisingTests.Examples()
        .Where(row => RuntimeValidated.Contains((string)row[0]) && HasStringBound((string)row[0]))
        .Select(row => new[] { row[0], row[2] });

    private static bool HasStringBound(string name) => ToolAdvertisingTests.Offered.Single(tool => tool.Name == name)
        .InputSchema.GetProperty("properties").EnumerateObject().Any(item => item.Value.TryGetProperty("maxLength", out _));

    private static void AssertTools(IReadOnlyList<HarnessToolDefinition> tools, JsonElement wire, bool tensorFold)
    {
        Assert.Equal(tools.Count, wire.GetArrayLength());
        for (var index = 0; index < tools.Count; index++)
        {
            var definition = wire[index].GetProperty("function");
            Assert.Equal(tools[index].Name, definition.GetProperty("name").GetString());
            Assert.Equal(tools[index].Description, definition.GetProperty("description").GetString());
            Assert.Equal(!tensorFold || tools[index].RequiresStrictArguments, definition.GetProperty("strict").GetBoolean());
            Assert.True(JsonElement.DeepEquals(tools[index].InputSchema, definition.GetProperty("parameters")));
        }
    }
}
