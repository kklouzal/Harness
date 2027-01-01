using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OpenAiCompatibleContextServiceTests
{
    [Fact]
    public async Task MetadataCompatibilityDoesNotRunOptionalThinkingDiscovery()
    {
        var handler = new RecordingHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            Assert.True(path is "/prefix/v1/models" or "/prefix/tokenize");
            if (path == "/prefix/tokenize")
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var messages = payload.RootElement.GetProperty("messages");
                Assert.Equal("user", messages[0].GetProperty("role").GetString());
                Assert.Equal("Harness compatibility probe.", messages[0].GetProperty("content").GetString());
                return Json("""{"count":10}""");
            }
            return path == "/prefix/v1/models"
                ? Json("""{"data":[{"id":"selected","max_model_len":8192}]}""")
                : throw new InvalidOperationException("Unexpected provider path.");
        });
        var provider = Provider() with { Type = ProviderTypes.Vllm, ConfigurationJson = "{}" };
        var metadata = await CreateService(handler).GetVllmMetadataAsync(provider, CancellationToken.None);
        Assert.Equal("compatible", metadata.Compatibility.Status);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("0.27.1+custom", true)]
    [InlineData("0.10.0", false)]
    public async Task ImageCountingChecksVersionAndUsesVisualTokenizePayload(string version, bool supported)
    {
        var tokenized = false;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/version")
                return Json(JsonSerializer.Serialize(new { version }));
            Assert.Equal("/prefix/tokenize", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("image_url", body.RootElement.GetProperty("messages")[4].GetProperty("content")[1].GetProperty("type").GetString());
            tokenized = true;
            return Json("{\"count\":1123}");
        });
        var service = CreateService(handler);
        if (supported)
            Assert.Equal(1123, await service.CountVllmPromptTokensAsync(Provider(), VllmImageViewTests.Messages(), "auto", CancellationToken.None));
        else
            await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => service.CountVllmPromptTokensAsync(
                Provider(), VllmImageViewTests.Messages(), "auto", CancellationToken.None));
        Assert.Equal(supported, tokenized);
    }

    [Theory]
    [InlineData("0.27.1+custom", true)]
    [InlineData("0.10.0", false)]
    public async Task VideoCountingChecksVersionAndUsesNativeVideoTokenizePayload(string version, bool supported)
    {
        var tokenized = false;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/version")
                return Json(JsonSerializer.Serialize(new { version }));
            Assert.Equal("/prefix/tokenize", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("video_url", body.RootElement.GetProperty("messages")[4].GetProperty("content")[1].GetProperty("type").GetString());
            tokenized = true;
            return Json("{\"count\":1123}");
        });
        var service = CreateService(handler);
        if (supported)
            Assert.Equal(1123, await service.CountVllmPromptTokensAsync(Provider(), VllmVideoViewTests.Messages(includeImage: false), "auto", CancellationToken.None));
        else
            await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => service.CountVllmPromptTokensAsync(
                Provider(), VllmVideoViewTests.Messages(includeImage: false), "auto", CancellationToken.None));
        Assert.Equal(supported, tokenized);
    }

    [Fact]
    public async Task VisualCountingAllowsLargerPayloadAndUsesProviderRejectionWithoutGeneration()
    {
        var reject = false;
        var image = new HarnessImageInput("data:image/png;base64," + new string('A', HarnessProviderLimits.MaxMediaInputBytes - 1024));
        // Transcript text plus encoded media exceeds the text request bound.
        var messages = VllmImageViewTests.Messages(image);
        messages[0] = HarnessMessage.User(new string('t', 5 * 1024 * 1024));
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/version")
                return Json("{\"version\":\"0.27.1\"}");
            Assert.Equal("/prefix/tokenize", request.RequestUri.AbsolutePath);
            Assert.True((await request.Content!.ReadAsByteArrayAsync()).Length > HarnessProviderLimits.MaxConversationRequestBytes);
            return reject ? new HttpResponseMessage(HttpStatusCode.BadRequest) : Json("{\"count\":2048}");
        });
        var service = CreateService(handler);
        Assert.Equal(2048, await service.CountVllmPromptTokensAsync(Provider(), messages, "auto", CancellationToken.None));
        reject = true;
        var error = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.CountVllmPromptTokensAsync(Provider(), messages, "auto", CancellationToken.None));
        Assert.Contains("HTTP 400", error.Message);
        Assert.Contains("no generation request", error.Message);
    }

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

        var capability = (await service.GetMetadataAsync(
            Provider("/models/gemma.gguf"), CancellationToken.None)).Capability;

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

        var capability = (await CreateService(handler).GetMetadataAsync(
            Provider(), CancellationToken.None)).Capability;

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

        var capability = (await CreateService(handler).GetMetadataAsync(
            Provider(), CancellationToken.None)).Capability;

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

        var capability = (await CreateService(handler)
            .GetMetadataAsync(Provider("/models/gemma.gguf"), CancellationToken.None)).Capability;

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

        var capability = (await CreateService(handler)
            .GetMetadataAsync(Provider("/models/gemma.gguf"), CancellationToken.None)).Capability;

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

        var capability = (await CreateService(handler).GetMetadataAsync(
            Provider(), CancellationToken.None)).Capability;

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

        var capability = (await CreateService(handler).GetMetadataAsync(
            Provider(), CancellationToken.None)).Capability;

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
            TimeSpan.FromMilliseconds(100), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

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
            PlaywrightPageTool.Name,
            PlaywrightPageTool.ActName,
            PlaywrightPageTool.InspectName,
            WebSearchTool.Name,
            WebFetchTool.Name,
            ExecInteractiveTool.Name,
            ExecStatusTool.Name,
            ExecHistoryTool.Name,
            ExecCancelTool.Name,
            ContextTools.StatusName,
            ContextTools.CompactName,
            FileTools.ListName,
            FileTools.SearchName,
            FileTools.ReadName,
            FileTools.EditName,
            FileTools.CreateName,
            AttachFileTool.Name,
            TextToSpeechTool.Name,
            ImageGenerateTool.Name,
            ImageEditTool.Name,
            ImageUpscaleTool.Name,
            VideoGenerateTool.Name,
            MediaViewTool.Name,
            SkillLookupTool.Name,
            SkillSaveTool.Name,
            MemoryTools.SearchName,
            MemoryTools.GetName,
            MemoryTools.ListName,
            MemoryTools.EditName,
            CronTools.ListName,
            CronTools.EditName,
            YieldUntilTool.Name,
            AskUserTool.Name, SubagentTools.SubagentName, TaskLedgerTool.Name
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
    public async Task ExactCountPreservesNoUserCallerTranscriptWithoutFabricatingAnAnchor()
    {
        string? applyBody = null;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/apply-template")
            {
                applyBody = await request.Content!.ReadAsStringAsync();
                return Json("{\"prompt\":\"rendered\"}");
            }
            return Json("{\"tokens\":[1]}");
        });

        var count = await CreateService(handler).CountPromptTokensAsync(
            Provider(), [HarnessMessage.Instruction("system"), HarnessMessage.Assistant("result")], CancellationToken.None);

        Assert.Equal(1, count);
        using var apply = JsonDocument.Parse(applyBody!);
        var messages = apply.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(new[] { ("system", "system"), ("assistant", "result") },
            messages.Select(message => (Assert.IsType<string>(message.GetProperty("role").GetString()),
                Assert.IsType<string>(message.GetProperty("content").GetString()))));
    }

    [Fact]
    public async Task NoUserNativeTemplateRejectionStaysExplicitAndNeverRecountsAFabricatedQuery()
    {
        var handler = new RecordingHandler(request =>
        {
            Assert.EndsWith("/apply-template", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("private template rejection details")
            };
        });
        var failure = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(handler).CountPromptTokensAsync(Provider(),
                [HarnessMessage.Instruction("system"), HarnessMessage.Assistant("result")], CancellationToken.None));
        Assert.Single(handler.Requests);
        Assert.Contains("HTTP 400", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"count\":1,\"count\":2}")]
    [InlineData("{\"count\":1,\"metadata\":{\"x\":1,\"x\":2}}")]
    public async Task ExactVllmCountRejectsDuplicateResponseFields(string json)
    {
        var service = CreateService(new RecordingHandler(_ => Json(json)));
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => service.CountVllmPromptTokensAsync(
            Provider(), [HarnessMessage.User("source")], "auto", CancellationToken.None));
    }

    [Theory]
    [InlineData("{\"prompt\":\"\\uD800\"}")]
    [InlineData("{\"prompt\":\"a\\u0000b\"}")]
    [InlineData("{\"prompt\":\"one\",\"prompt\":\"two\"}")]
    public async Task ExactLlamaTemplateRejectsAmbiguousOrMalformedTextWithoutTokenizing(string json)
    {
        var handler = new RecordingHandler(_ => Json(json));
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => CreateService(handler).CountPromptTokensAsync(
            Provider(), [HarnessMessage.User("source")], CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("{\"data\":[{\"id\":\"\\uD800\"}]}")]
    [InlineData("{\"data\":[{\"id\":\"a\\u0000b\"}]}")]
    [InlineData("{\"data\":[{\"id\":\"one\",\"id\":\"two\"}]}")]
    public async Task ModelCatalogRejectsAmbiguousOrMalformedIdentity(string json)
    {
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => CreateService(
            new RecordingHandler(_ => Json(json))).ListModelsAsync(Provider(), CancellationToken.None));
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
                HarnessTranscript.SummaryDerivedArguments(),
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
        Assert.DoesNotContain(
            "provider_tool_pair_summary",
            turns[3].GetProperty("content").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ToolPairSummaryProducesMinimalSummaryDerivedArguments()
    {
        using var arguments = JsonDocument.Parse(
            HarnessTranscript.SummaryDerivedArguments());

        Assert.True(arguments.RootElement.GetProperty("summaryDerived").GetBoolean());
        Assert.Equal("provider_pair_summary", arguments.RootElement.GetProperty("source").GetString());
        Assert.Equal(2, arguments.RootElement.EnumerateObject().Count());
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
            TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: ThinkingTestConfiguration.QualifiedVllm());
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
        Assert.False(payload.RootElement.TryGetProperty("tool_choice", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VllmCountingClassifiesOversizedResponsesWithoutWeakeningTheLimit(bool declaredLength)
    {
        var body = "{\"count\":1,\"padding\":\""
            + new string('x', OpenAiCompatibleContextService.MaxTemplateResponseBytes) + "\"}";
        var handler = new RecordingHandler(_ =>
        {
            var response = Json(body);
            // An understated length forces overflow through the bounded stream.
            if (!declaredLength) response.Content.Headers.ContentLength = 1;
            return response;
        });
        var exception = await Assert.ThrowsAsync<ProviderPromptMeasurementTooLargeException>(() =>
            CreateService(handler).CountPlainVllmPromptTokensAsync(
                Provider(), [HarnessMessage.User("source")], CancellationToken.None));
        Assert.Contains("token-count response", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task VllmMalformedCountIsNotClassifiedAsOversized()
    {
        var handler = new RecordingHandler(_ => Json("{\"count\":\"invalid\"}"));
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            CreateService(handler).CountPlainVllmPromptTokensAsync(
                Provider(), [HarnessMessage.User("source")], CancellationToken.None));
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
            service.GetMetadataAsync(Provider(), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CountPromptTokensAsync(
                Provider(),
                HarnessTranscript.Create("system", []),
                cancellation.Token));
    }

    [Fact]
    public async Task RuntimeSystemProbeUsesTheActualLlamaTemplateWithLateSystemOrdering()
    {
        string? body = null;
        var service = CreateService(new RecordingHandler(async (request, _) =>
        {
            Assert.Equal("/prefix/apply-template", request.RequestUri!.AbsolutePath);
            body = await request.Content!.ReadAsStringAsync();
            return Json("{\"prompt\":\"Harness runtime-system-message capability probe base instruction. " +
                "[Harness runtime-system-message capability probe: late instruction] [Harness runtime-system-message capability probe: completed-tool instruction]\"}");
        }));

        Assert.True(await service.ProbeRuntimeSystemMessageAsync(
            Provider(), isVllm: false, "llama.cpp", CancellationToken.None));

        using var document = JsonDocument.Parse(body!);
        Assert.Equal(
            ["system", "user", "assistant", "system", "user", "assistant", "tool", "system"],
            document.RootElement.GetProperty("messages").EnumerateArray()
                .Select(message => message.GetProperty("role").GetString()));
    }

    [Theory]
    [InlineData(400, "incompatible")]
    [InlineData(422, "incompatible")]
    [InlineData(500, "unavailable")]
    [InlineData(503, "unavailable")]
    [InlineData(200, "unavailable")]
    [InlineData(0, "unavailable")]
    public async Task VllmCompatibilityDoesNotPresentUnknownTransportOrMalformedDataAsUnsupported(int status, string expected)
    {
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/v1/models")
                return Task.FromResult(Json("""{"data":[{"id":"selected","max_model_len":8192}]}"""));
            Assert.Equal("/prefix/tokenize", request.RequestUri.AbsolutePath);
            if (status == 0) throw new HttpRequestException("Private transport details");
            return Task.FromResult(status == 200 ? Json("""{"count":"invalid"}""")
                : new HttpResponseMessage((HttpStatusCode)status));
        });
        var metadata = await CreateService(handler).GetVllmMetadataAsync(
            Provider() with { Type = ProviderTypes.Vllm }, CancellationToken.None);
        Assert.Equal(expected, metadata.Compatibility.Status);
        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain("Private transport details", metadata.Compatibility.Detail ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeSystemProbeUsesVllmTokenizeAndTreatsTemplateRejectionAsUnsupported()
    {
        var paths = new List<string>();
        var accepted = CreateService(new RecordingHandler(async (request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/prefix/detokenize")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("selected", body.RootElement.GetProperty("model").GetString());
                Assert.Equal(
                    [11L, 12L, 13L],
                    body.RootElement.GetProperty("tokens").EnumerateArray()
                        .Select(token => token.GetInt64()));
                return Json(
                    "{\"prompt\":\"Harness runtime-system-message capability probe base instruction. " +
                    "[Harness runtime-system-message capability probe: late instruction] [Harness runtime-system-message capability probe: completed-tool instruction]\"}");
            }
            return request.RequestUri.AbsolutePath == "/prefix/tokenize"
                ? Json("{\"count\":3,\"tokens\":[11,12,13]}")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        Assert.True(await accepted.ProbeRuntimeSystemMessageAsync(
            Provider() with { Type = ProviderTypes.Vllm },
            isVllm: true,
            "vLLM",
            CancellationToken.None));
        Assert.Equal(["/prefix/tokenize", "/prefix/detokenize"], paths);

        var rejected = CreateService(new RecordingHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.UnprocessableEntity))));
        Assert.False(await rejected.ProbeRuntimeSystemMessageAsync(
            Provider(), isVllm: false, "llama.cpp", CancellationToken.None));

        var ignored = CreateService(new RecordingHandler((_, _) => Task.FromResult(
            Json("{\"prompt\":\"Only the base instruction survived.\"}"))));
        Assert.False(await ignored.ProbeRuntimeSystemMessageAsync(
            Provider(), isVllm: false, "llama.cpp", CancellationToken.None));

        var vllmIgnored = CreateService(new RecordingHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/prefix/tokenize"
                ? Json("{\"count\":1,\"tokens\":[42]}")
                : Json("{\"prompt\":\"Only the base instruction survived.\"}"))));
        Assert.False(await vllmIgnored.ProbeRuntimeSystemMessageAsync(
            Provider() with { Type = ProviderTypes.Vllm },
            isVllm: true,
            "vLLM",
            CancellationToken.None));
    }

    [Fact]
    public async Task RuntimeSystemProbeDoesNotMisclassifyTransientProviderFailure()
    {
        var service = CreateService(new RecordingHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));

        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.ProbeRuntimeSystemMessageAsync(
                Provider(), isVllm: false, "llama.cpp", CancellationToken.None));
    }

    // A connection drop after the headers surfaces from the body stream as an
    // IOException (HttpIOException), not an HttpRequestException. It is
    // provider unavailability like any other transport failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeSystemProbeClassifiesABodyDisconnectAsUnavailable(bool vllm)
    {
        var service = CreateService(new RecordingHandler((_, _) => Task.FromResult(DisconnectingJson())));
        await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.ProbeRuntimeSystemMessageAsync(
                vllm ? Provider() with { Type = ProviderTypes.Vllm } : Provider(),
                vllm, vllm ? "vLLM" : "llama.cpp", CancellationToken.None));
    }

    [Fact]
    public async Task PropsBodyDisconnectIsUnavailableSlotDiscovery()
    {
        var service = CreateService(new RecordingHandler((_, _) => Task.FromResult(DisconnectingJson())));
        var failure = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.GetLlamaTotalSlotsAsync(Provider(), CancellationToken.None));
        Assert.Contains("HTTP transport", failure.Message);
    }

    private static HttpResponseMessage DisconnectingJson() => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(new DisconnectingStream(Encoding.UTF8.GetBytes("{\"prompt\":\"partial")))
        {
            Headers = { ContentType = MediaTypeHeaderValue.Parse("application/json") }
        }
    };

    private sealed class DisconnectingStream(byte[] prefix) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position == prefix.Length) throw new IOException("The response ended prematurely.");
            var read = Math.Min(count, prefix.Length - position);
            Array.Copy(prefix, position, buffer, offset, read);
            position += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RuntimeSystemProbeRejectsNonObjectResponses(bool vllm, bool detokenize)
    {
        foreach (var json in new[] { "[]", "null", "true", "42", "\"provider data\"" })
            await AssertInvalidProbeResponseAsync(vllm, detokenize, json);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RuntimeSystemProbeRejectsDuplicateFieldsBeforeCapabilityDecision(bool vllm, bool detokenize)
    {
        // This otherwise-valid response would attest either protocol. Duplicate
        // fields must fail instead of granting or denying capability by order.
        var prompt = "Harness runtime-system-message capability probe base instruction. "
            + "[Harness runtime-system-message capability probe: late instruction] "
            + "[Harness runtime-system-message capability probe: completed-tool instruction]";
        var valid = JsonSerializer.Serialize(new { prompt, count = 1, tokens = new[] { 1 } });
        foreach (var duplicate in new[]
                 {
                     ",\"prompt\":" + JsonSerializer.Serialize(prompt),
                     ",\"count\":1", ",\"tokens\":[1]"
                 })
            await AssertInvalidProbeResponseAsync(vllm, detokenize, valid[..^1] + duplicate + "}");
    }

    private static async Task AssertInvalidProbeResponseAsync(bool vllm, bool detokenize, string json)
    {
        var paths = new List<string>();
        var service = CreateService(new RecordingHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return Task.FromResult(Json(detokenize && path == "/prefix/tokenize"
                ? "{\"count\":1,\"tokens\":[1]}" : json));
        }));
        var failure = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.ProbeRuntimeSystemMessageAsync(
                Provider(), vllm, vllm ? "vLLM" : "llama.cpp", CancellationToken.None));
        Assert.Contains("runtime-system-message capability", failure.Message);
        Assert.Equal(detokenize ? ["/prefix/tokenize", "/prefix/detokenize"]
            : new[] { vllm ? "/prefix/tokenize" : "/prefix/apply-template" }, paths);
    }

    [Fact]
    public void SharedGenerationAndTemplateRequestsAdvertiseIdenticalToolsAndChoice()
    {
        var messages = HarnessTranscript.Create("system", []);
        using var generation = JsonDocument.Parse(
            OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                "selected", messages, stream: true, maxCompletionTokens: 512));
        using var template = JsonDocument.Parse(
            OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages));

        Assert.Equal(
            generation.RootElement.GetProperty("tools").GetRawText(),
            template.RootElement.GetProperty("tools").GetRawText());
        Assert.Equal(
            generation.RootElement.GetProperty("tool_choice").GetRawText(),
            template.RootElement.GetProperty("tool_choice").GetRawText());
        Assert.Equal(512, generation.RootElement.GetProperty("max_tokens").GetInt32());
    }

    private static OpenAiCompatibleContextService CreateService(HttpMessageHandler handler) =>
        new(new StubHttpClientFactory(handler), ThinkingTestConfiguration.UnavailableMetadata());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeContextCountingAllowsLargerResponsesThanSummaryAdmission(bool vllm)
    {
        var body = "{\"count\":1,\"tokens\":[1],\"padding\":\""
            + new string('x', OpenAiCompatibleContextService.MaxTemplateResponseBytes) + "\"}";
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("apply-template", StringComparison.Ordinal)
            ? Json("{\"prompt\":\"source\"}") : Json(body));
        var service = CreateService(handler);
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.User("source")];
        var count = vllm
            ? await service.CountVllmPromptTokensAsync(Provider(), messages, "auto", CancellationToken.None)
            : await service.CountPromptTokensAsync(Provider(), messages, CancellationToken.None);
        Assert.Equal(1, count);
        await Assert.ThrowsAsync<ProviderPromptMeasurementTooLargeException>(() => vllm
            ? service.CountPlainVllmPromptTokensAsync(Provider(), messages, CancellationToken.None)
            : service.CountPlainPromptTokensAsync(Provider(), messages, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeContextMeasurementRemainsBounded(bool vllm)
    {
        var handler = new RecordingHandler(_ =>
        {
            var response = Json("{}");
            response.Content.Headers.ContentLength = OpenAiCompatibleContextService.MaxContextMeasurementResponseBytes + 1;
            return response;
        });
        var service = CreateService(handler);
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.User("source")];
        await Assert.ThrowsAsync<ProviderPromptMeasurementTooLargeException>(() => vllm
            ? service.CountVllmPromptTokensAsync(Provider(), messages, "auto", CancellationToken.None)
            : service.CountPromptTokensAsync(Provider(), messages, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EscapedSummaryRequestOverflowIsRejectedBeforeSending(bool vllm)
    {
        var handler = new RecordingHandler(_ => Json("{}"));
        var service = CreateService(handler);
        IReadOnlyList<HarnessMessage> messages = [HarnessMessage.User(new string('\u0001', 800_000))];
        await Assert.ThrowsAsync<ProviderPromptMeasurementTooLargeException>(() => vllm
            ? service.CountPlainVllmPromptTokensAsync(Provider(), messages, CancellationToken.None)
            : service.CountPlainPromptTokensAsync(Provider(), messages, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LlamaTemplateOverflowIsASizeFailureWithOrWithoutReliableLength(bool declaredLength)
    {
        var handler = new RecordingHandler(_ =>
        {
            var response = Json("{\"prompt\":\"" + new string('x', OpenAiCompatibleContextService.MaxTemplateResponseBytes) + "\"}");
            if (!declaredLength) response.Content.Headers.ContentLength = 1;
            return response;
        });
        await Assert.ThrowsAsync<ProviderPromptMeasurementTooLargeException>(() =>
            CreateService(handler).CountPlainPromptTokensAsync(Provider(),
                [HarnessMessage.User("source")], CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LlamaOrchestrationAllowsContextAdvertisedOnlyByProps()
    {
        var service = CreateService(new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("props", StringComparison.Ordinal)
                ? Json("""
                    {"default_generation_settings":{"n_ctx":8192},"chat_template_caps":{
                      "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                    """)
                : Json("""
                    {"data":[{"id":"selected"}],"models":[{"model":"selected","capabilities":["completion"]}]}
                    """)));
        var metadata = await service.GetLlamaOrchestrationMetadataAsync(Provider(), CancellationToken.None);
        Assert.Equal(8192, metadata.Capability.ContextMaximum);
        Assert.Equal("compatible", metadata.Compatibility.Status);
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("vllm-count")]
    [InlineData("llama-count")]
    public async Task RequiredContextOperationsAllowValidResponsesBeyondProbeDeadline(string operation)
    {
        var handler = new RecordingHandler(async (request, cancellationToken) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("apply-template", StringComparison.Ordinal))
                await Task.Delay(TimeSpan.FromMilliseconds(2200), cancellationToken);
            return request.RequestUri.AbsolutePath switch
            {
                "/prefix/v1/models" => Json("{\"data\":[{\"id\":\"selected\",\"max_model_len\":262144}]}"),
                "/prefix/apply-template" => Json("{\"prompt\":\"rendered\"}"),
                _ => Json("{\"count\":3,\"tokens\":[1,2,3]}")
            };
        });
        var service = CreateService(handler);
        if (operation == "metadata")
            Assert.Equal(262144, (await service.GetVllmOrchestrationMetadataAsync(
                Provider(), CancellationToken.None)).Capability.ContextMaximum);
        else if (operation == "vllm-count")
            Assert.Equal(3, await service.CountPlainVllmPromptTokensAsync(
                Provider(), [HarnessMessage.User("input")], CancellationToken.None));
        else
            Assert.Equal(3, await service.CountPlainPromptTokensAsync(
                Provider(), [HarnessMessage.User("input")], CancellationToken.None));
    }

    [Theory]
    [InlineData("{}", "data array")]
    [InlineData("[]", "JSON object")]
    [InlineData("{\"data\":[]}", "absent")]
    [InlineData("{\"data\":[{\"id\":\"selected\"}]}", "context maximum")]
    public async Task RequiredMetadataReportsSafeSpecificFailure(string body, string expected)
    {
        var service = CreateService(new RecordingHandler(_ => Json(body)));
        var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.GetVllmOrchestrationMetadataAsync(Provider(), CancellationToken.None));
        Assert.Contains(expected, exception.Message);
        Assert.Contains("model metadata discovery", exception.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequiredMetadataDistinguishesCallerCancellationFromProviderTimeout(bool callerCancels)
    {
        var service = CreateService(new RecordingHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        }));
        using var caller = new CancellationTokenSource();
        var provider = Provider() with { RequestTimeout = TimeSpan.FromMilliseconds(100) };
        if (callerCancels)
        {
            provider = provider with { RequestTimeout = TimeSpan.FromSeconds(10) };
            caller.CancelAfter(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.GetVllmOrchestrationMetadataAsync(provider, caller.Token));
        }
        else
        {
            var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
                service.GetVllmOrchestrationMetadataAsync(provider, caller.Token));
            Assert.Contains("model metadata discovery timed out", exception.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactCountingReportsOperationalTimeout(bool vllm)
    {
        var service = CreateService(new RecordingHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json("{}");
        }));
        var provider = Provider() with { RequestTimeout = TimeSpan.FromMilliseconds(100) };
        var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() => vllm
            ? service.CountVllmPromptTokensAsync(provider, [HarnessMessage.User("input")], "auto", CancellationToken.None)
            : service.CountPromptTokensAsync(provider, [HarnessMessage.User("input")], CancellationToken.None));
        Assert.Contains("exact prompt counting timed out", exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(9)]
    public async Task RequiredMetadataReportsHttpStatusWithoutProviderBody(int? retryAfter)
    {
        var service = CreateService(new RecordingHandler(_ =>
        {
            var refusal = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("sensitive provider diagnostic") };
            if (retryAfter is { } seconds) refusal.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return refusal;
        }));
        var exception = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(() =>
            service.GetVllmOrchestrationMetadataAsync(Provider(), CancellationToken.None));
        Assert.Contains("HTTP 503", exception.Message);
        Assert.DoesNotContain("sensitive", exception.ToString());
        // The status survives the metadata-discovery wrapper, so the run pauses for the outage (or retries) instead of
        // failing: found live, when a LiteLLM route's /v1/models answered 502 for minutes while chat still worked.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        // So does the wait the provider asked for: then it is full, not down.
        Assert.Equal(retryAfter is { } wait ? new(ProviderTransientRetry.FailureKind.RateLimited, 503, TimeSpan.FromSeconds(wait))
            : new(ProviderTransientRetry.FailureKind.ServerError, 503, null),
            ProviderTransientRetry.Classify(exception, providerDeadlineExpired: false));
    }

    private static ProviderConfig Provider(string model = "selected") => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        "Test provider",
        ProviderTypes.LlamaCpp,
        new Uri("http://provider.invalid/prefix/"),
        model,
        TimeSpan.FromSeconds(120),
        true,
        0, ConfigurationJson: ThinkingTestConfiguration.Boolean);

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
