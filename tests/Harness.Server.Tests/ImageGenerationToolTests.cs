using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ImageGenerationToolTests
{
    [Fact]
    public void MisspelledNegativePromptIsRejectedWithAnActionableSchemaCorrection()
    {
        Assert.False(ImageGenerateTool.TryParseArguments(
            "{\"prompt\":\"subject\",\"et_negative_prompt\":\"blur\"}", out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("unsupported property 'et_negative_prompt'", error);
        Assert.Contains("Use exactly prompt and negative_prompt", error);
        Assert.Contains("No image was generated", error);
        Assert.True(ImageGenerateTool.TryParseArguments(
            "{\"prompt\":\"subject\",\"negative_prompt\":\"blur\"}", out _, out _));
    }

    [Fact]
    public void SchemaRequiresOnlyTwoPromptsAndExplainsTheirDifferentRoles()
    {
        // Assert the actual request schema independently of argument-parser behavior.
        Assert.Equal("image_generate", ImageGenerateTool.Name);
        Assert.Equal(ImageGenerateTool.Name, ImageGenerateTool.ToolDefinition.Name);
        Assert.Contains("not scripts/direct API calls", ImageGenerateTool.ToolDefinition.Description, StringComparison.Ordinal);
        Assert.Contains("unless requested", ImageGenerateTool.ToolDefinition.Description, StringComparison.Ordinal);
        var schema = ImageGenerateTool.ToolDefinition.InputSchema;
        Assert.Equal(new[] { "prompt", "negative_prompt" }, schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(new[] { "prompt", "negative_prompt", "mode", "source_image" }, schema.GetProperty("properties").EnumerateObject().Select(value => value.Name));
        Assert.Equal(new[] { "txt2img", "img2img" }, schema.GetProperty("properties").GetProperty("mode").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain("base64", schema.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("negative_prompt", schema.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("exclusions in negative_prompt", schema.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Avoid negations", schema.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"width\"", schema.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"seed\"", schema.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"prompt\":null}")]
    [InlineData("{\"prompt\":\" \"}")]
    [InlineData("{\"prompt\":\"image\",\"prompt\":\"other\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":null}")]
    [InlineData("{\"prompt\":\"image\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\" \"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"width\":1024}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"height\":1024}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"seed\":-1}")]
    [InlineData("{\"prompt\":\"image\",\"width\":63}")]
    [InlineData("{\"prompt\":\"image\",\"width\":65}")]
    [InlineData("{\"prompt\":\"image\",\"height\":2056}")]
    [InlineData("{\"prompt\":\"image\",\"height\":64.5}")]
    [InlineData("{\"prompt\":\"image\",\"width\":\"64\"}")]
    [InlineData("{\"prompt\":\"image\",\"seed\":-2}")]
    [InlineData("{\"prompt\":\"image\",\"seed\":4294967296}")]
    [InlineData("{\"prompt\":\"image\",\"seed\":null}")]
    [InlineData("{\"prompt\":\"image\",\"batch_size\":20}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"mode\":\"inpaint\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"mode\":\"img2img\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"mode\":null}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"source_image\":null}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"source_image\":\"../outside.png\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"source_image\":\"/outside.png\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"source_image_base64\":\"AAAA\"}")]
    public void RejectsInvalidOrUnboundedArguments(string json)
    {
        Assert.False(ImageGenerateTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void AcceptsMinimalAndBoundaryArgumentsWithoutInventingDefaults()
    {
        Assert.True(ImageGenerateTool.TryParseArguments("{\"prompt\":\"image\",\"negative_prompt\":\"blur\"}", out var minimal, out var error), error);
        Assert.Equal(new ProviderImageGenerationRequest("image", "blur"), minimal);
        var json = JsonSerializer.Serialize(new
        {
            prompt = new string('p', ProviderImageGenerationContract.MaxPromptCharacters),
            negative_prompt = new string('n', ProviderImageGenerationContract.MaxPromptCharacters)
        });
        Assert.True(ImageGenerateTool.TryParseArguments(json, out var parsed, out error), error);
        Assert.Equal(ProviderImageGenerationContract.MaxPromptCharacters, parsed!.NegativePrompt.Length);
        Assert.False(ImageGenerateTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            prompt = new string('p', ProviderImageGenerationContract.MaxPromptCharacters + 1),
            negative_prompt = "blur"
        }), out _, out _));
        Assert.False(ImageGenerateTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            prompt = "image",
            negative_prompt = new string('n', ProviderImageGenerationContract.MaxPromptCharacters + 1)
        }), out _, out _));
    }

    [Fact]
    public void PromptLimitCountsUnicodeScalarsLikeTheSchema()
    {
        var text = string.Concat(Enumerable.Repeat("🌄", ProviderImageGenerationContract.MaxPromptCharacters));
        Assert.True(ImageGenerateTool.TryParseArguments(JsonSerializer.Serialize(new { prompt = text, negative_prompt = text }), out var request, out _));
        Assert.Equal(text, ProviderImageGenerationContract.Validate(request!).Prompt);
        Assert.False(ImageGenerateTool.TryParseArguments(JsonSerializer.Serialize(new { prompt = text + "x", negative_prompt = text }), out _, out _));
        Assert.False(ImageGenerateTool.TryParseArguments(JsonSerializer.Serialize(new { prompt = text, negative_prompt = text + "x" }), out _, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void ImagePromptsRejectInvalidScalarsBeforeSerialization(int scalar)
    {
        var invalid = "subject" + (char)scalar + "detail";
        Assert.False(ProviderImageGenerationContract.ValidPrompt(invalid));
        Assert.Throws<ArgumentException>(() => ProviderImageGenerationContract.Validate(new ProviderImageGenerationRequest(invalid, "blur")));
        Assert.Throws<ArgumentException>(() => ProviderImageGenerationContract.Validate(new ProviderImageGenerationRequest("subject", invalid)));
        const string valid = "subject 🌄 and literal \\u0000";
        Assert.Equal(valid, ProviderImageGenerationContract.Validate(new ProviderImageGenerationRequest(valid, "blur")).Prompt);
    }

    [Theory]
    [InlineData("img2img")]
    public void ExplicitSourcesAreParsedBeforeWorkspaceResolution(string mode)
    {
        Assert.True(ImageGenerateTool.TryParseArguments(JsonSerializer.Serialize(new
        {
            prompt = "image",
            negative_prompt = "blur",
            mode,
            source_image = "inputs/source.png"
        }), out var request, out var error), error);
        Assert.Equal(mode, request!.Mode);
        Assert.Equal("inputs/source.png", request.SourceImagePath);
        Assert.Null(request.SourceImageBase64);
        Assert.Throws<ArgumentException>(() => ProviderImageGenerationContract.Validate(request));
        Assert.Equal(request with { SourceImageBase64 = "AAAA" }, ProviderImageGenerationContract.Validate(
            request with { SourceImageBase64 = "AAAA" }));
    }

    [Fact]
    public void Txt2ImgRejectsSourceInsteadOfSilentlyIgnoringIt()
    {
        Assert.False(ImageGenerateTool.TryParseArguments(
            "{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"mode\":\"txt2img\",\"source_image\":\"inputs/source.png\"}",
            out _, out var error));
        Assert.Contains("Use img2img", error);
    }

    [Fact]
    public void SourceTransportIsBounded()
    {
        var boundary = new ProviderImageGenerationRequest("image", "blur", "img2img", SourceImageBase64:
            new string('A', ProviderImageGenerationContract.MaxSourceImageBase64Characters));
        Assert.Same(boundary, ProviderImageGenerationContract.Validate(boundary));
        Assert.Throws<ArgumentException>(() => ProviderImageGenerationContract.Validate(boundary with
        { SourceImageBase64 = boundary.SourceImageBase64 + "A" }));
        Assert.Throws<ArgumentException>(() => ProviderImageGenerationContract.Validate(boundary with { SourceImageBase64 = "" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidWorkspaceSourceFailsBeforeProviderOrPersistence(bool oversized)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "harness-image-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            var path = Path.Combine(workspace, "source.png");
            await File.WriteAllBytesAsync(path, oversized
                ? new byte[ProviderImageGenerationContract.MaxSourceImageBytes + 1]
                : new byte[] { 137, 80, 78, 71 });
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Postgres"] = "unused" }).Build();
            var service = new AssistantAttachmentService(configuration, null!, new ProviderImageGenerationService(null!, null!));
            var error = await Assert.ThrowsAsync<IOException>(() => service.GenerateImageAsync(null!, Guid.NewGuid(),
                Guid.NewGuid(), workspace, new("image", "blur", "img2img", "source.png"), CancellationToken.None));
            Assert.Contains(oversized ? "byte limit" : "PNG", error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(workspace, "outbox")));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }
}

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task VerifyImageGenerationAsync(bool configured, bool invalidImage = false, bool sourceImage = false)
    {
        var fixture = await CreateFixture();
        try
        {
            var bytes = invalidImage ? new byte[] { 137, 80, 78, 71 }
                : GeneratedImageSanitizerTests.CreatePng(metadata: true);
            var expectedBytes = GeneratedImageSanitizerTests.CreatePng(metadata: false);
            var succeeds = configured && !invalidImage;
            var capability = new StubImageGenerationProvider(bytes);
            var provider = new ProviderConfig(Guid.NewGuid(), fixture.UserId, "Images",
                capability.Descriptor.Type, new Uri("http://images.invalid/"), "checkpoint",
                TimeSpan.FromSeconds(10), true, 0);
            var registry = new StaticImageGenerationRegistry(fixture.UserId, configured ? provider : null);
            var adapters = new ProviderAdapterCatalog([capability]);
            var service = new AssistantAttachmentService(
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                new ProviderSpeechService(registry, adapters), new ProviderImageGenerationService(registry, adapters));
            var calls = new[]
            {
                new
                {
                    index = 0, id = "generate-image", type = "function",
                    function = new
                    {
                        name = ImageGenerateTool.Name,
                        arguments = sourceImage
                            ? "{\"prompt\":\"A mountain\",\"negative_prompt\":\"blur\",\"mode\":\"img2img\",\"source_image\":\"source.png\"}"
                            : "{\"prompt\":\"A mountain\",\"negative_prompt\":\"blur\"}"
                    }
                }
            };
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                ++providerCalls == 1 ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                    : Sse(HttpStatusCode.OK, TextStream("Image result.")))));
            var workspace = Workspace(fixture);
            if (sourceImage)
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "source.png"), bytes);
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString,
                new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                workspace, client, claim, providerContextService: CreateProviderContextService(),
                assistantAttachments: service);
            Assert.Equal(fixture.UserId, Assert.Single(registry.RequestedOwners));
            if (configured)
            {
                var generated = Assert.Single(capability.Requests);
                Assert.Equal(provider.Id, generated.Provider.Id);
                Assert.Equal(sourceImage
                    ? new ProviderImageGenerationRequest("A mountain", "blur", "img2img", "source.png", Convert.ToBase64String(bytes))
                    : new ProviderImageGenerationRequest("A mountain", "blur"), generated.Request);
            }
            else Assert.Empty(capability.Requests);

            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                SELECT status, provider_result_content FROM tool_executions
                WHERE run_id=@run AND provider_tool_name='image_generate';
                """, connection))
            {
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(succeeds ? "succeeded" : "execution_failed", reader.GetString(0));
                var content = reader.GetString(1);
                Assert.DoesNotContain(Convert.ToBase64String(bytes), content, StringComparison.Ordinal);
                Assert.True(content.Length < 2048);
                if (succeeds)
                {
                    using var result = JsonDocument.Parse(content);
                    Assert.Equal("attached", result.RootElement.GetProperty("status").GetString());
                    Assert.Equal("next_assistant_message", result.RootElement.GetProperty("delivery").GetString());
                    Assert.Equal(42, result.RootElement.GetProperty("generation").GetProperty("seed").GetInt64());
                    var relativePath = result.RootElement.GetProperty("workspace_path").GetString()!;
                    Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(Path.Combine(
                        workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), relativePath)));
                }
                else if (!configured) Assert.Contains("image-generation default", content, StringComparison.Ordinal);
                Assert.False(await reader.ReadAsync());
            }
            await using (var command = new NpgsqlCommand("""
                SELECT attachment.original_file_name, attachment.kind, attachment.media_type,
                       attachment.content, message.content
                FROM message_attachments attachment
                INNER JOIN tool_executions tool ON tool.id=attachment.source_tool_execution_id
                LEFT JOIN messages message ON message.id=attachment.message_id
                WHERE tool.run_id=@run;
                """, connection))
            {
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.Equal(succeeds, await reader.ReadAsync());
                if (succeeds)
                {
                    Assert.Equal("generated.png", reader.GetString(0));
                    Assert.Equal("image", reader.GetString(1));
                    Assert.Equal("image/png", reader.GetString(2));
                    Assert.Equal(expectedBytes, reader.GetFieldValue<byte[]>(3));
                    Assert.Equal("Image result.", reader.GetString(4));
                    Assert.False(await reader.ReadAsync());
                }
            }
            if (!succeeds)
            {
                var outbox = Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "outbox");
                Assert.True(!Directory.Exists(outbox) || !Directory.EnumerateFiles(outbox, "*", SearchOption.AllDirectories).Any());
            }
            await using var toolIdQuery = new NpgsqlCommand(
                "SELECT id FROM tool_executions WHERE run_id=@run AND provider_tool_name='image_generate'", connection);
            toolIdQuery.Parameters.AddWithValue("run", fixture.RunId);
            var toolId = (Guid)(await toolIdQuery.ExecuteScalarAsync())!;
            var previewContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            var previewConfig = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            var preview = await AttachmentEndpoints.PreviewGeneratedImageAsync(toolId, previewContext.Response,
                previewConfig, new CurrentIdentity(new CurrentUser(fixture.UserId, "Owner")), new MediaMemoryGate(), CancellationToken.None);
            if (succeeds)
            {
                var file = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.FileContentHttpResult>(preview);
                Assert.Equal(expectedBytes, file.FileContents.ToArray());
                Assert.Equal("image/png", file.ContentType);
                Assert.Equal("nosniff", previewContext.Response.Headers.XContentTypeOptions.ToString());
            }
            else Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.NotFound>(preview);
            var hidden = await AttachmentEndpoints.PreviewGeneratedImageAsync(toolId,
                new Microsoft.AspNetCore.Http.DefaultHttpContext().Response, previewConfig,
                new CurrentIdentity(new CurrentUser(Guid.NewGuid(), "Other")), new MediaMemoryGate(), CancellationToken.None);
            Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.NotFound>(hidden);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
        }
    }

    private sealed class StaticImageGenerationRegistry(Guid ownerId, ProviderConfig? provider) : IProviderRegistryReader
    {
        internal List<Guid> RequestedOwners { get; } = [];
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid id, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultImageGenerationAsync(Guid owner, CancellationToken token)
        {
            RequestedOwners.Add(owner);
            return Task.FromResult(owner == ownerId ? provider : null);
        }
    }

    private sealed class StubImageGenerationProvider(byte[] bytes) : IProviderPlugin, IProviderImageGenerationCapability
    {
        internal List<(ProviderConfig Provider, ProviderImageGenerationRequest Request)> Requests { get; } = [];
        public ProviderPluginDescriptor Descriptor { get; } = new(
            "test-image-generation", "Test image generation", ProviderCapabilities.ImageGeneration, []);
        public Task<ProviderGeneratedImage> GenerateAsync(
            ProviderConfig provider, ProviderImageGenerationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add((provider, request));
            return Task.FromResult(new ProviderGeneratedImage(bytes, "image/png", 1024, 1024, 42));
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ImageGenerationToolCases
    {
        [PostgreSqlFact]
        public Task ImageGenerationUsesOwnerDefaultAndAttachesImageOnce() => VerifyImageGenerationAsync(true);

        [PostgreSqlFact]
        public Task ImageGenerationWithoutOwnerDefaultDoesNotGenerateOrAttach() => VerifyImageGenerationAsync(false);

        [PostgreSqlFact]
        public Task ImageGenerationWithInvalidImageDoesNotPersistOrAttach() => VerifyImageGenerationAsync(true, invalidImage: true);

        [PostgreSqlFact]
        public Task ImageGenerationResolvesWorkspaceSourceWithoutEchoingItsBytes() => VerifyImageGenerationAsync(true, sourceImage: true);
    }
}
