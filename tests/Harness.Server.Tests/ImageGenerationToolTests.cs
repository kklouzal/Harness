using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ImageGenerationToolTests
{
    [Fact]
    public void SchemaRequiresOnlyTwoPromptsAndExplainsTheirDifferentRoles()
    {
        // Assert the actual request schema independently of argument-parser behavior.
        Assert.Equal("image_generate", ImageGenerateTool.Name);
        Assert.Equal(ImageGenerateTool.Name, ImageGenerateTool.ToolDefinition.Name);
        Assert.Contains("not scripts/direct API calls", ImageGenerateTool.ToolDefinition.Description, StringComparison.Ordinal);
        Assert.Contains("unless explicitly requested", ImageGenerateTool.ToolDefinition.Description, StringComparison.Ordinal);
        var schema = ImageGenerateTool.ToolDefinition.InputSchema;
        Assert.Equal(new[] { "prompt", "negative_prompt" }, schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(new[] { "prompt", "negative_prompt" }, schema.GetProperty("properties").EnumerateObject().Select(value => value.Name));
        Assert.Contains("negative_prompt", schema.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Put exclusions in negative_prompt", schema.GetRawText(), StringComparison.Ordinal);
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
}

public sealed partial class RunWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public Task ImageGenerationUsesOwnerDefaultAndAttachesImageOnce() => VerifyImageGenerationAsync(true);

    [PostgreSqlFact]
    public Task ImageGenerationWithoutOwnerDefaultDoesNotGenerateOrAttach() => VerifyImageGenerationAsync(false);

    [PostgreSqlFact]
    public Task ImageGenerationWithInvalidImageDoesNotPersistOrAttach() => VerifyImageGenerationAsync(true, invalidImage: true);

    private static async Task VerifyImageGenerationAsync(bool configured, bool invalidImage = false)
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
                        arguments = "{\"prompt\":\"A mountain\",\"negative_prompt\":\"blur\"}"
                    }
                }
            };
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                ++providerCalls == 1 ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                    : Sse(HttpStatusCode.OK, TextStream("Image result.")))));
            var workspace = Workspace(fixture);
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
                Assert.Equal(new ProviderImageGenerationRequest("A mountain", "blur"), generated.Request);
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
                        workspace.EnsureAgentWorkspace(fixture.AgentId), relativePath)));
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
                var outbox = Path.Combine(workspace.EnsureAgentWorkspace(fixture.AgentId), "outbox");
                Assert.True(!Directory.Exists(outbox) || !Directory.EnumerateFiles(outbox, "*", SearchOption.AllDirectories).Any());
            }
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
}
