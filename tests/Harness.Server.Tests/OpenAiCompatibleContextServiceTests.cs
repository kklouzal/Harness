using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OpenAiCompatibleContextServiceTests
{
    [Fact]
    public async Task Capability_CorroboratesMatchingMetadata_AndUsesPrefixedPaths()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("{\"default_generation_settings\":{\"n_ctx\":8192}}"),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"/models/gemma.gguf\",\"n_ctx\":8192,\"n_ctx_train\":131072}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var service = CreateService(handler);

        var capability = await service.GetCapabilityAsync(
            Provider("/models/gemma.gguf"), CancellationToken.None);

        Assert.Equal("available", capability.Status);
        Assert.Equal(8192, capability.ContextMaximum);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, x => Assert.Equal(HttpMethod.Get, x.Method));
        Assert.Equal(
            ["/prefix/props", "/prefix/v1/models"],
            handler.Requests.Select(x => x.Path).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Capability_FallsBackWhenOneSourceIsUnavailable(bool propsAvailable)
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" when propsAvailable => Json("{\"default_generation_settings\":{\"n_ctx\":4096}}"),
            "/prefix/v1/models" when !propsAvailable => Json("{\"data\":[{\"id\":\"selected\",\"meta\":{\"n_ctx\":4096}}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var capability = await CreateService(handler).GetCapabilityAsync(
            Provider(), CancellationToken.None);

        Assert.Equal("available", capability.Status);
        Assert.Equal(4096, capability.ContextMaximum);
    }

    [Fact]
    public async Task Capability_ReturnsExplicitInconsistentStateOnDisagreement()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("{\"default_generation_settings\":{\"n_ctx\":4096}}"),
            _ => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":8192}]}"),
        });

        var capability = await CreateService(handler).GetCapabilityAsync(
            Provider(), CancellationToken.None);

        Assert.Equal("inconsistent", capability.Status);
        Assert.Null(capability.ContextMaximum);
    }

    [Fact]
    public async Task Metadata_RequiresAdvertisedChatAndToolCapabilities()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("""
                {"default_generation_settings":{"n_ctx":8192},"chat_template_caps":{
                  "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                """),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":8192}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var metadata = await CreateService(handler).GetMetadataAsync(
            Provider(), CancellationToken.None);

        Assert.Equal("available", metadata.Capability.Status);
        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Metadata_FailsClosedWhenRequiredCapabilityIsMissing()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("""
                {"default_generation_settings":{"n_ctx":8192},"chat_template_caps":{
                  "supports_tools":true,"supports_tool_calls":false,"supports_system_role":true}}
                """),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":8192}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var metadata = await CreateService(handler).GetMetadataAsync(
            Provider(), CancellationToken.None);

        Assert.Equal("incompatible", metadata.Compatibility.Status);
    }

    [Fact]
    public async Task Admission_ReservesCompletionBudgetAfterExactPromptCount()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("""
                {"default_generation_settings":{"n_ctx":5000},"chat_template_caps":{
                  "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                """),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":5000}]}"),
            "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}"),
            "/prefix/tokenize" => Json("{\"tokens\":[1,2,3]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var admission = await CreateService(handler).GetAdmissionAsync(
            Provider(),
            HarnessTranscript.Create("system", []),
            CancellationToken.None);

        Assert.Equal(new ProviderAdmission(5000, 3, 901), admission);
        Assert.Equal(
            ["/prefix/props", "/prefix/v1/models", "/prefix/apply-template", "/prefix/tokenize"],
            handler.Requests.Select(x => x.Path));
    }

    [Fact]
    public async Task Admission_UsesCurrentRuntimeCompletionReserve()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("""
                {"default_generation_settings":{"n_ctx":5000},"chat_template_caps":{
                  "supports_tools":true,"supports_tool_calls":true,"supports_parallel_tool_calls":false,
                  "supports_tool_responses":true,"supports_system_role":true}}
                """),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"meta\":{\"n_ctx_train\":5000}}]}"),
            "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}"),
            "/prefix/tokenize" => Json("{\"tokens\":[1,2,3]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var admission = await CreateService(handler, reservedCompletionTokens: 1024).GetAdmissionAsync(
            Provider(),
            HarnessTranscript.Create("system", []),
            CancellationToken.None);

        Assert.Equal(new ProviderAdmission(5000, 3, 3973), admission);
    }

    [Fact]
    public async Task Admission_UsesLiveMaximumMinusHeadroomAndPromptFeasibility()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("""
                {"default_generation_settings":{"n_ctx":262144},"chat_template_caps":{
                  "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                """),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":262144}]}"),
            "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}"),
            "/prefix/tokenize" => Json("{\"tokens\":[1,2,3]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var admission = await CreateService(handler).GetAdmissionAsync(
            Provider(),
            HarnessTranscript.Create("system", []),
            CancellationToken.None);

        Assert.Equal(new ProviderAdmission(262144, 3, 258045), admission);
    }

    [Fact]
    public async Task Admission_RejectsPromptThatWouldConsumeCompletionReserve()
    {
        var tokens = string.Join(',', Enumerable.Range(1, 905));
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("""
                {"default_generation_settings":{"n_ctx":5000},"chat_template_caps":{
                  "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                """),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":5000}]}"),
            "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}"),
            "/prefix/tokenize" => Json($"{{\"tokens\":[{tokens}]}}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateService(handler).GetAdmissionAsync(
                Provider(),
                HarnessTranscript.Create("system", []),
                CancellationToken.None));

        Assert.Contains("4096 context tokens are reserved as headroom", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Capability_MatchesOnlyExactConfiguredLiveModel_AndIgnoresTrainingContext()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/prefix/v1/models" => Json("""
                {"data":[
                  {"id":"gemma.gguf","n_ctx":111},
                  {"id":"/models/gemma.gguf-extra","n_ctx":222},
                  {"id":"/models/gemma.gguf","n_ctx_train":131072,"metadata":{"n_ctx":8192}}
                ]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var capability = await CreateService(handler)
            .GetCapabilityAsync(Provider("/models/gemma.gguf"), CancellationToken.None);

        Assert.Equal("available", capability.Status);
        Assert.Equal(8192, capability.ContextMaximum);
    }

    [Fact]
    public async Task Capability_DoesNotUseTrainingContextAsRuntimeFallback()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"/models/gemma.gguf\",\"n_ctx_train\":131072}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var capability = await CreateService(handler)
            .GetCapabilityAsync(Provider("/models/gemma.gguf"), CancellationToken.None);

        Assert.Equal("unavailable", capability.Status);
        Assert.Null(capability.ContextMaximum);
    }

    [Fact]
    public async Task Capability_ToleratesMalformedAndOversizeSourcesAsUnavailable()
    {
        var oversized = new string('x', OpenAiCompatibleContextService.MaxMetadataResponseBytes + 1);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/props" => Json("not-json"),
            _ => Json($"{{\"padding\":\"{oversized}\"}}")
        });

        var capability = await CreateService(handler).GetCapabilityAsync(
            Provider(), CancellationToken.None);

        Assert.Equal("unavailable", capability.Status);
        Assert.Null(capability.ContextMaximum);
    }

    [Fact]
    public async Task Capability_BoundsProviderTimeout()
    {
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Json("{}");
        });
        var started = DateTime.UtcNow;

        var capability = await CreateService(handler).GetCapabilityAsync(
            Provider(), CancellationToken.None);

        Assert.Equal("unavailable", capability.Status);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Metadata_RespectsShorterConfiguredProviderTimeout()
    {
        var handler = new RecordingHandler(async (request, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            return request.RequestUri!.AbsolutePath switch
            {
                "/prefix/props" => Json("""
                    {"default_generation_settings":{"n_ctx":8192},"chat_template_caps":{
                      "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                    """),
                "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"n_ctx\":8192}]}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Short timeout provider", ProviderTypes.LlamaCpp,
            new Uri("http://provider.invalid/prefix/"), "selected",
            TimeSpan.FromMilliseconds(100), true, 0);

        var metadata = await CreateService(handler).GetMetadataAsync(provider, CancellationToken.None);

        Assert.Equal("unavailable", metadata.Capability.Status);
        Assert.Equal("unavailable", metadata.Compatibility.Status);
    }

    [Fact]
    public async Task ExactCount_AppliesTemplateThenTokenizesRenderedContentWithSpecialToken()
    {
        string? applyBody = null;
        string? tokenizeBody = null;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/apply-template")
            {
                applyBody = await request.Content!.ReadAsStringAsync();
                return Json("{\"prompt\":\"rendered exact prompt\"}");
            }

            tokenizeBody = await request.Content!.ReadAsStringAsync();
            return Json("{\"tokens\":[1,2,3,4]}");
        });
        var messages = HarnessTranscript.Create(
            "system",
            new[] { ("user", "durable") },
            "candidate");

        var count = await CreateService(handler).CountPromptTokensAsync(
            Provider(), messages, CancellationToken.None);

        Assert.Equal(4, count);
        Assert.Equal(["/prefix/apply-template", "/prefix/tokenize"], handler.Requests.Select(x => x.Path));
        using var apply = JsonDocument.Parse(applyBody!);
        Assert.False(apply.RootElement.TryGetProperty("model", out _));
        Assert.Equal("auto", apply.RootElement.GetProperty("tool_choice").GetString());
        var tools = apply.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(new[]
        {
            ExecTool.Name,
            ExecStatusTool.Name,
            ExecCancelTool.Name,
            FileTools.ReadName,
            FileTools.EditName,
            FileTools.CreateName,
            MemoryTools.SearchName,
            MemoryTools.GetName,
            MemoryTools.WriteName
        }, tools.Select(tool => tool.GetProperty("function").GetProperty("name").GetString()));
        Assert.Equal(
            HarnessToolCatalog.All.Select(definition => definition.InputSchema.GetRawText()),
            tools.Select(tool => tool.GetProperty("function").GetProperty("parameters").GetRawText()));
        Assert.All(tools, tool =>
            Assert.True(tool.GetProperty("function").GetProperty("strict").GetBoolean()));
        Assert.Equal(
            new[] { ("system", "system"), ("user", "durable"), ("user", "candidate") },
            apply.RootElement.GetProperty("messages").EnumerateArray()
                .Select(x => (x.GetProperty("role").GetString()!, x.GetProperty("content").GetString()!)));
        using var tokenize = JsonDocument.Parse(tokenizeBody!);
        Assert.Equal("rendered exact prompt", tokenize.RootElement.GetProperty("content").GetString());
        Assert.True(tokenize.RootElement.GetProperty("add_special").GetBoolean());
    }

    [Fact]
    public void DurableHistory_ReconstructsToolTurnsAndChronologyDeterministically()
    {
        var runId = Guid.Parse("10000000-0000-0000-0000-000000000000");
        var toolTurnId = Guid.Parse("20000000-0000-0000-0000-000000000000");
        var assistantToolMessageId = Guid.Parse("30000000-0000-0000-0000-000000000000");
        var at = DateTime.UnixEpoch;
        var messages = new[]
        {
            new HarnessDurableMessage(
                Guid.Parse("00000000-0000-0000-0000-000000000004"), runId, 3,
                "assistant", "after tool", at.AddSeconds(4)),
            new HarnessDurableMessage(
                assistantToolMessageId, runId, 1,
                "assistant", "calling tool", at.AddSeconds(3)),
            new HarnessDurableMessage(
                Guid.Parse("00000000-0000-0000-0000-000000000002"), runId, 0,
                "user", "run user", at.AddSeconds(2)),
            new HarnessDurableMessage(
                Guid.Parse("00000000-0000-0000-0000-000000000001"), null, null,
                "user", "ordinary user", at.AddSeconds(1))
        };
        var tools = new[]
        {
            new HarnessDurableToolExecution(
                Guid.Parse("00000000-0000-0000-0000-000000000003"), runId, 1,
                "call_1", "exec", "{\"command\":\"pwd\"}", "done",
                false, toolTurnId, assistantToolMessageId, at.AddSeconds(3))
        };

        var first = HarnessTranscript.Create("system", messages, tools);
        var restarted = HarnessTranscript.Create(
            "system", messages.Reverse().ToArray(), tools.Reverse().ToArray());
        var firstJson = JsonSerializer.Serialize(OpenAiChatMessageTranslator.Translate(first));

        Assert.Equal(
            firstJson,
            JsonSerializer.Serialize(OpenAiChatMessageTranslator.Translate(restarted)));
        using var json = JsonDocument.Parse(firstJson);
        var reconstructed = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(["system", "user", "user", "assistant", "tool", "assistant"],
            reconstructed.Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("ordinary user", reconstructed[1].GetProperty("content").GetString());
        Assert.Equal("run user", reconstructed[2].GetProperty("content").GetString());
        Assert.Equal("calling tool", reconstructed[3].GetProperty("content").GetString());
        Assert.Equal("call_1", reconstructed[3].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("call_1", reconstructed[4].GetProperty("tool_call_id").GetString());
        Assert.Equal("done", reconstructed[4].GetProperty("content").GetString());
        Assert.Equal("after tool", reconstructed[5].GetProperty("content").GetString());
    }

    [Fact]
    public void RetiredToolPairProjectionUsesProviderValidSummaryDerivedCallAndResult()
    {
        const string summary =
            "{\"kind\":\"provider_tool_pair_summary\",\"summaryDerived\":true,\"content\":\"listed files\"}";
        var runId = Guid.NewGuid();
        var toolId = Guid.NewGuid();
        var messages = new[]
        {
            new HarnessDurableMessage(
                Guid.NewGuid(), runId, 0, "user", "continue", DateTime.UnixEpoch)
        };
        var tools = new[]
        {
            new HarnessDurableToolExecution(
                toolId, runId, 1, "call_retired", "exec",
                ToolPairCompactionMaintenance.SummaryDerivedArguments(summary),
                summary, true, Guid.NewGuid(), null, DateTime.UnixEpoch)
        };

        var projected = HarnessTranscript.Create("system", messages, tools);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(
            OpenAiChatMessageTranslator.Translate(projected)));
        var turns = json.RootElement.EnumerateArray().ToArray();
        var argumentsJson = turns[2].GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("arguments").GetString()!;
        using var arguments = JsonDocument.Parse(argumentsJson);

        Assert.Equal("assistant", turns[2].GetProperty("role").GetString());
        Assert.Equal("exec", turns[2].GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("name").GetString());
        Assert.True(arguments.RootElement.GetProperty("summaryDerived").GetBoolean());
        Assert.Equal("provider_pair_summary", arguments.RootElement.GetProperty("source").GetString());
        Assert.Equal("tool", turns[3].GetProperty("role").GetString());
        Assert.StartsWith(
            "Durable summary of the earlier tool call/result pair: ",
            turns[3].GetProperty("content").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("listed files", turns[3].GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DistinctDurableToolTurnsRemainSequentialInsteadOfBecomingOneParallelBatch()
    {
        var runId = Guid.NewGuid();
        var messages = new[]
        {
            new HarnessDurableMessage(
                Guid.NewGuid(), runId, 0, "user", "work", DateTime.UnixEpoch)
        };
        var tools = new[]
        {
            new HarnessDurableToolExecution(
                Guid.NewGuid(), runId, 1, "call_1", "exec", "{\"command\":\"one\"}",
                "result one", false, Guid.NewGuid(), null, DateTime.UnixEpoch.AddSeconds(1)),
            new HarnessDurableToolExecution(
                Guid.NewGuid(), runId, 2, "call_2", "exec", "{\"command\":\"two\"}",
                "result two", false, Guid.NewGuid(), null, DateTime.UnixEpoch.AddSeconds(2))
        };

        var transcript = HarnessTranscript.Create("system", messages, tools);

        Assert.Equal(
            [
                HarnessMessageKind.Instruction,
                HarnessMessageKind.User,
                HarnessMessageKind.Assistant,
                HarnessMessageKind.ToolResult,
                HarnessMessageKind.Assistant,
                HarnessMessageKind.ToolResult
            ],
            transcript.Select(message => message.Kind));
        Assert.Equal("call_1", Assert.Single(transcript[2].ToolCalls).CallId);
        Assert.Equal("call_1", transcript[3].ToolCallId);
        Assert.Equal("call_2", Assert.Single(transcript[4].ToolCalls).CallId);
        Assert.Equal("call_2", transcript[5].ToolCallId);
    }

    [Fact]
    public async Task ExactCount_AcceptsLlamaCppJsonContentTypeWithUtf8Charset()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}", "application/json; charset=utf-8"),
            "/prefix/tokenize" => Json("{\"tokens\":[1,2]}", "application/json; charset=utf-8"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var count = await CreateService(handler).CountPromptTokensAsync(
            Provider(),
            HarnessTranscript.Create("system", []),
            CancellationToken.None);

        Assert.Equal(2, count);
    }

    [Fact]
    public async Task VllmMetadataAndExactCount_UseModelsAndChatTokenizeContracts()
    {
        string? tokenizeBody = null;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/v1/models")
            {
                return Json("{\"data\":[{\"id\":\"selected\",\"max_model_len\":262144}]}");
            }

            tokenizeBody = await request.Content!.ReadAsStringAsync();
            return Json("{\"count\":321,\"max_model_len\":262144,\"tokens\":[1,2]}");
        });
        var service = CreateService(handler);
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "vLLM", ProviderTypes.Vllm,
            new Uri("http://provider.invalid/prefix/"), "selected",
            TimeSpan.FromSeconds(30), true, 0);
        var messages = HarnessTranscript.Create("system", [("user", "hello")]);

        var metadata = await service.GetVllmMetadataAsync(provider, CancellationToken.None);
        var count = await service.CountVllmPromptTokensAsync(provider, messages, "required", CancellationToken.None);

        Assert.Equal("available", metadata.Capability.Status);
        Assert.Equal(262144, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal(321, count);
        Assert.Equal(["/prefix/v1/models", "/prefix/tokenize", "/prefix/tokenize"], handler.Requests.Select(x => x.Path));
        using var payload = JsonDocument.Parse(tokenizeBody!);
        Assert.Equal("selected", payload.RootElement.GetProperty("model").GetString());
        Assert.True(payload.RootElement.GetProperty("add_generation_prompt").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("add_special_tokens").GetBoolean());
        Assert.NotEmpty(payload.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
    }

    [Fact]
    public async Task CapabilityAndExactCount_PropagateCallerCancellation()
    {
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Json("{}");
        });
        var service = CreateService(handler);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetCapabilityAsync(Provider(), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CountPromptTokensAsync(
                Provider(),
                HarnessTranscript.Create("system", []),
                cancellation.Token));
    }

    [Fact]
    public void SharedGenerationAndTemplateRequestsAdvertiseIdenticalToolsAndChoice()
    {
        var messages = HarnessTranscript.Create("system", []);
        using var generation = JsonDocument.Parse(
            LlamaCppRequestBuilder.SerializeChatRequest(
                "selected", messages, stream: true, maxCompletionTokens: 512));
        using var template = JsonDocument.Parse(
            LlamaCppRequestBuilder.SerializeApplyTemplateRequest(messages));

        Assert.Equal(
            generation.RootElement.GetProperty("tools").GetRawText(),
            template.RootElement.GetProperty("tools").GetRawText());
        Assert.Equal(
            generation.RootElement.GetProperty("tool_choice").GetRawText(),
            template.RootElement.GetProperty("tool_choice").GetRawText());
        Assert.Equal(512, generation.RootElement.GetProperty("max_tokens").GetInt32());
    }

    private static OpenAiCompatibleContextService CreateService(
        HttpMessageHandler handler,
        int reservedCompletionTokens = 4096) => new(
        new StubHttpClientFactory(handler),
        new StaticRuntimeSettingsAccessor(reservedCompletionTokens));

    private static ProviderConfig Provider(string model = "selected") => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "Test provider",
        ProviderTypes.LlamaCpp,
        new Uri("http://provider.invalid/prefix/"),
        model,
        TimeSpan.FromSeconds(120),
        true,
        0);

    private static HttpResponseMessage Json(
        string content,
        string contentType = "application/json") => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content)
            {
                Headers = { ContentType = MediaTypeHeaderValue.Parse(contentType) }
            }
        };

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;
        private readonly object _gate = new();
        internal List<(HttpMethod Method, string Path)> Requests { get; } = [];

        internal RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        internal RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) =>
            _response = response;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_gate) Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return _response(request, cancellationToken);
        }
    }
}
