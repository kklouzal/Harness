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
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name,
            "{\"prompt\":\"subject\",\"et_negative_prompt\":\"blur\"}", out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("unsupported property 'et_negative_prompt'", error);
        Assert.Contains("Use exactly prompt and negative_prompt", error);
        Assert.Contains("No image was generated", error);
        Assert.True(ImageTools.TryParse(ImageGenerateTool.Name,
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
        Assert.Equal(new[] { "prompt", "negative_prompt", "size", "background", "yield" }, schema.GetProperty("properties").EnumerateObject().Select(value => value.Name));
        Assert.Equal(new[] { "square", "portrait", "landscape" }, schema.GetProperty("properties").GetProperty("size").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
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
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"size\":\"huge\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"size\":null}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"mode\":\"img2img\"}")]
    [InlineData("{\"prompt\":\"image\",\"negative_prompt\":\"blur\",\"source_image\":\"in.png\"}")]
    public void RejectsInvalidOrUnboundedArguments(string json)
    {
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name, json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void AcceptsMinimalAndBoundaryArgumentsWithoutInventingDefaults()
    {
        Assert.True(ImageTools.TryParse(ImageGenerateTool.Name, "{\"prompt\":\"image\",\"negative_prompt\":\"blur\"}", out var minimal, out var error), error);
        Assert.Equal(new ImageGenerateArguments("image", "blur", 1024, 1024), minimal);
        foreach (var (size, width, height) in new[] { ("square", 1024, 1024), ("portrait", 832, 1216), ("landscape", 1216, 832) })
        {
            Assert.True(ImageTools.TryParse(ImageGenerateTool.Name,
                $$"""{"prompt":"image","negative_prompt":"blur","size":"{{size}}"}""", out var sized, out error), error);
            Assert.Equal(new ImageGenerateArguments("image", "blur", width, height), sized);
        }
        // The former way to start from an image names the tool that does it now.
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name,
            """{"prompt":"image","negative_prompt":"blur","mode":"img2img","source_image":"in.png"}""", out _, out error));
        Assert.Contains("image_edit starts from an existing image", error, StringComparison.Ordinal);
        var json = JsonSerializer.Serialize(new
        {
            prompt = new string('p', ProviderImageGenerationContract.MaxPromptCharacters),
            negative_prompt = new string('n', ProviderImageGenerationContract.MaxPromptCharacters)
        });
        Assert.True(ImageTools.TryParse(ImageGenerateTool.Name, json, out var parsed, out error), error);
        Assert.Equal(ProviderImageGenerationContract.MaxPromptCharacters, Assert.IsType<ImageGenerateArguments>(parsed).NegativePrompt.Length);
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name, JsonSerializer.Serialize(new
        {
            prompt = new string('p', ProviderImageGenerationContract.MaxPromptCharacters + 1),
            negative_prompt = "blur"
        }), out _, out _));
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name, JsonSerializer.Serialize(new
        {
            prompt = "image",
            negative_prompt = new string('n', ProviderImageGenerationContract.MaxPromptCharacters + 1)
        }), out _, out _));
    }

    [Fact]
    public void PromptLimitCountsUnicodeScalarsLikeTheSchema()
    {
        var text = string.Concat(Enumerable.Repeat("🌄", ProviderImageGenerationContract.MaxPromptCharacters));
        Assert.True(ImageTools.TryParse(ImageGenerateTool.Name, JsonSerializer.Serialize(new { prompt = text, negative_prompt = text }), out var request, out _));
        Assert.Equal(text, Assert.IsType<ImageGenerateArguments>(request).Prompt);
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name, JsonSerializer.Serialize(new { prompt = text + "x", negative_prompt = text }), out _, out _));
        Assert.False(ImageTools.TryParse(ImageGenerateTool.Name, JsonSerializer.Serialize(new { prompt = text, negative_prompt = text + "x" }), out _, out _));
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
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b"}""", null, 0, null, false)]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","strength":0.05}""", 0.05, 0, null, false)]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","strength":1,"mask_image":"m.png","invert_mask":true}""", 1.0, 0, "m.png", true)]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[{"left":0,"top":0,"right":100,"bottom":50},{"bottom":2,"right":2,"top":1,"left":1}]}""", null, 2, null, false)]
    public void EditArgumentsAreParsed(string json, double? strength, int areas, string? mask, bool invert)
    {
        Assert.True(ImageTools.TryParse(ImageEditTool.Name, json, out var parsed, out var error), error);
        var edit = Assert.IsType<ImageEditArguments>(parsed);
        Assert.Equal(("in.png", "a", "b", strength, areas, mask, invert),
            (edit.SourceImage, edit.Prompt, edit.NegativePrompt, edit.Strength, edit.Areas.Count, edit.MaskImage, edit.InvertMask));
        if (areas > 0) Assert.Equal(new ImageArea(1, 1, 2, 2), edit.Areas[1]);
    }

    [Theory]
    [InlineData("""{"prompt":"a","negative_prompt":"b"}""", "source_image")]
    [InlineData("""{"source_image":"in.png","prompt":"a"}""", "negative_prompt")]
    [InlineData("""{"source_image":"../in.png","prompt":"a","negative_prompt":"b"}""", "workspace-relative")]
    [InlineData("""{"source_image":"/in.png","prompt":"a","negative_prompt":"b"}""", "workspace-relative")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","mask_image":"..\\m.png"}""", "mask_image must be")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","strength":0}""", "strength")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","strength":1.01}""", "strength")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","strength":"0.5"}""", "strength must be a number")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[]}""", "areas must be")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[{"left":0,"top":0,"right":10}]}""", "areas must be")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[{"left":0,"top":0,"right":10,"width":10}]}""", "areas must be")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[{"left":10,"top":0,"right":10,"bottom":5}]}""", "areas must be")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[{"left":0,"top":0,"right":640,"bottom":480}]}""", "percent")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","areas":[{"left":0,"top":0,"right":10,"bottom":10}],"mask_image":"m.png"}""", "not both")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","invert_mask":true}""", "invert_mask needs")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","invert_mask":1,"mask_image":"m.png"}""", "true or false")]
    [InlineData("""{"source_image":"in.png","prompt":"a","negative_prompt":"b","seed":1}""", "optional: strength, areas or mask_image")]
    public void InvalidEditArgumentsSayWhatToCorrect(string json, string expected)
    {
        Assert.False(ImageTools.TryParse(ImageEditTool.Name, json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"source_image":"in.png"}""", 2, false, null)]
    [InlineData("""{"source_image":"in.png","scale":4,"kind":"drawing"}""", 4, true, null)]
    [InlineData("""{"source_image":"in.png","scale":1}""", 0, false, "scale must be 2, 3 or 4")]
    [InlineData("""{"source_image":"in.png","scale":2.5}""", 0, false, "scale must be 2, 3 or 4")]
    [InlineData("""{"source_image":"in.png","kind":"face"}""", 0, false, "photo or drawing")]
    [InlineData("""{"scale":2}""", 0, false, "source_image")]
    public void UpscaleArgumentsAreParsed(string json, int scale, bool drawing, string? expected)
    {
        Assert.Equal(expected is null, ImageTools.TryParse(ImageUpscaleTool.Name, json, out var arguments, out var error));
        if (expected is null) Assert.Equal(new ImageUpscaleArguments("in.png", scale, drawing), arguments);
        else Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void UpscalingStaysWithinTheLargestPicture()
    {
        static ProviderImageUpscaleRequest Request(int width, int height, int scale) => new(new SourceImage([], width, height), scale, false);
        Assert.Equal(4, ProviderImageGenerationContract.Validate(Request(1024, 1024, 4)).Scale);
        Assert.Contains("Use scale 3.", Assert.Throws<ArgumentException>(() =>
            ProviderImageGenerationContract.Validate(Request(1300, 1300, 4))).Message, StringComparison.Ordinal);
        Assert.Contains("Crop the picture", Assert.Throws<ArgumentException>(() =>
            ProviderImageGenerationContract.Validate(Request(4100, 100, 2))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEditTakesItsCanvasFromTheSourceAndItsMaskFromTheAreas()
    {
        await InWorkspaceAsync(async workspace =>
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace, "in.png"), ImageArea.Mask(1500, 1000, [new(0, 0, 100, 100)]));
            await File.WriteAllBytesAsync(Path.Combine(workspace, "mask.png"), ImageArea.Mask(1500, 1000, [new(0, 0, 50, 50)]));
            await File.WriteAllBytesAsync(Path.Combine(workspace, "small.png"), ImageArea.Mask(150, 100, [new(0, 0, 50, 50)]));
            await File.WriteAllBytesAsync(Path.Combine(workspace, "long.png"), ImageArea.Mask(1000, 200, [new(0, 0, 50, 50)]));
            var edit = new ImageEditArguments("in.png", "a", "b", null, [], null, false);
            Task<ProviderImageGenerationRequest> Request(ImageEditArguments arguments) =>
                AssistantAttachmentService.EditRequestAsync(workspace, arguments, CancellationToken.None);

            var whole = await Request(edit);
            Assert.Equal((1256, 840, 0.6, (1256, 840)), (whole.Width, whole.Height, whole.Edit!.Strength, whole.Result));
            Assert.Null(whole.Edit.Mask);

            var part = await Request(edit with { Areas = [new(10, 10, 20, 20)], InvertMask = true });
            Assert.Equal((1024, 1024, 1.0, (1500, 1000)), (part.Width, part.Height, part.Edit!.Strength, part.Result));
            Assert.Equal(ImageArea.Mask(1500, 1000, [new(10, 10, 20, 20)]), part.Edit.Mask);
            Assert.True(part.Edit.InvertMask);

            var painted = await Request(edit with { MaskImage = "mask.png", Strength = 0.4 });
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(workspace, "mask.png")), painted.Edit!.Mask);
            Assert.Equal(0.4, painted.Edit.Strength);

            Assert.Contains("mask_image is 150×100; it must have the source's size, 1500×1000",
                (await Assert.ThrowsAsync<IOException>(() => Request(edit with { MaskImage = "small.png" }))).Message, StringComparison.Ordinal);
            // A long strip repeats its subject as a whole; a part of it can be edited.
            Assert.Contains("at most 4 times", (await Assert.ThrowsAsync<ArgumentException>(() =>
                Request(edit with { SourceImage = "long.png" }))).Message, StringComparison.Ordinal);
            Assert.Equal((1000, 200), (await Request(edit with { SourceImage = "long.png", Areas = [new(0, 0, 9, 9)] })).Result);
        });
    }

    [Theory]
    [InlineData(1000, 1000, 1024, 1024)]
    [InlineData(6000, 4000, 1256, 840)]
    [InlineData(1080, 1920, 768, 1368)]
    [InlineData(400, 100, 2048, 512)]
    public void EveryEditCanvasIsValidAndHasAboutOneMegapixel(int width, int height, int canvasWidth, int canvasHeight)
    {
        var canvas = ProviderImageGenerationContract.EditCanvas(width, height);
        Assert.Equal((canvasWidth, canvasHeight), canvas);
        ProviderImageGenerationContract.Validate(new ProviderImageGenerationRequest("a", "b", canvas.Width, canvas.Height));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidWorkspaceSourceFailsBeforeProviderOrPersistence(bool oversized)
    {
        await InWorkspaceAsync(async workspace =>
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace, "source.png"), oversized ? new byte[SourceImage.MaxBytes + 1] : "text"u8.ToArray());
            foreach (var call in SourceCalls(workspace, new()))
                Assert.Contains(oversized ? "byte limit" : "source_image must be a PNG, JPEG or WebP image",
                    (await Assert.ThrowsAsync<IOException>(call)).Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(workspace, "outbox")));
        });
    }

    [Fact]
    public async Task ACallWithASourceNeedsAShareOfTheMediaBudgetBeforeTheProviderIsAsked()
    {
        await InWorkspaceAsync(async workspace =>
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace, "source.png"), ImageArea.Mask(64, 64, []));
            var memory = new MediaMemoryGate(maximumWaiters: 0);
            using var others = await memory.AcquireAsync(MediaMemoryGate.DefaultBudgetBytes, TimeSpan.Zero, CancellationToken.None);
            foreach (var call in SourceCalls(workspace, memory))
                Assert.Equal(NodeErrors.MediaBusy, (await Assert.ThrowsAsync<MediaRefusalException>(call)).Code);
        });
    }

    // An edit and an upscale of source.png by a service without a provider.
    private static IEnumerable<Func<Task>> SourceCalls(string workspace, MediaMemoryGate memory)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Postgres"] = "unused" }).Build();
        var service = new AssistantAttachmentService(configuration, null!, new ProviderImageGenerationService(null!, null!), memory);
        var claim = new RunWorker.RunClaim(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "provider", "test", null, "model",
            null, TimeSpan.FromSeconds(30), AgentId: Guid.NewGuid());
        return new ImageToolArguments[]
            { new ImageEditArguments("source.png", "image", "blur", null, [], null, false), new ImageUpscaleArguments("source.png", 2, false) }
            .Select(arguments => (Func<Task>)(() => service.GenerateImageAsync(claim, Guid.NewGuid(), Guid.NewGuid(), workspace, arguments, CancellationToken.None)));
    }

    private static async Task InWorkspaceAsync(Func<string, Task> test)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "harness-image-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try { await test(workspace); }
        finally { Directory.Delete(workspace, recursive: true); }
    }
}

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task VerifyImageGenerationAsync(bool configured, bool invalidImage = false, string tool = ImageGenerateTool.Name)
    {
        var fixture = await CreateFixture();
        try
        {
            var bytes = invalidImage ? new byte[] { 137, 80, 78, 71 }
                : GeneratedImageSanitizerTests.CreatePng(metadata: true);
            var expectedBytes = GeneratedImageSanitizerTests.CreatePng(metadata: false);
            var succeeds = configured && !invalidImage;
            var memory = new MediaMemoryGate();
            var capability = new StubImageGenerationProvider(bytes, memory);
            var provider = new ProviderConfig(Guid.NewGuid(), fixture.UserId, "Images",
                capability.Descriptor.Type, new Uri("http://images.invalid/"), "checkpoint",
                TimeSpan.FromSeconds(10), true, 0);
            var registry = new StaticImageGenerationRegistry(fixture.UserId, configured ? provider : null);
            var adapters = new ProviderAdapterCatalog([capability]);
            var service = new AssistantAttachmentService(
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                new ProviderSpeechService(registry, adapters), new ProviderImageGenerationService(registry, adapters), memory);
            var calls = new[]
            {
                new
                {
                    index = 0, id = "generate-image", type = "function",
                    function = new
                    {
                        name = tool,
                        arguments = tool switch
                        {
                            ImageEditTool.Name => """{"prompt":"A mountain","negative_prompt":"blur","source_image":"source.png","areas":[{"left":0,"top":0,"right":50,"bottom":50}]}""",
                            ImageUpscaleTool.Name => """{"source_image":"source.png"}""",
                            _ => """{"prompt":"A mountain","negative_prompt":"blur"}"""
                        }
                    }
                }
            };
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                ++providerCalls == 1 ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                    : Sse(HttpStatusCode.OK, TextStream("Image result.")))));
            var workspace = Workspace(fixture);
            var source = ImageArea.Mask(512, 512, [new(0, 0, 100, 100)]);
            if (tool == ImageEditTool.Name) source = bytes;
            if (tool != ImageGenerateTool.Name)
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "source.png"), source);
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString,
                new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                workspace, client, claim, providerContextService: CreateProviderContextService(),
                assistantAttachments: service);
            Assert.Equal(fixture.UserId, Assert.Single(registry.RequestedOwners));
            if (configured)
            {
                Assert.Equal(provider.Id, Assert.Single(capability.Providers));
                // A call with a source holds its share of the media budget while it runs, and gives it back.
                Assert.Equal(tool != ImageGenerateTool.Name, capability.HeldMemory > 0);
                Assert.Equal(0, memory.HeldBytes);
                if (tool == ImageUpscaleTool.Name)
                {
                    var upscale = Assert.Single(capability.Upscales);
                    Assert.Equal((512, 512, 2), (upscale.Source.Width, upscale.Source.Height, upscale.Scale));
                    Assert.Equal(source, upscale.Source.Content);
                }
                else
                {
                    var generated = Assert.Single(capability.Requests);
                    Assert.Equal(("A mountain", "blur"), (generated.Prompt, generated.NegativePrompt));
                    Assert.Equal(tool == ImageEditTool.Name ? bytes : null, generated.Edit?.Source.Content);
                }
            }
            else Assert.Empty(capability.Providers);

            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand("""
                SELECT status, provider_result_content FROM tool_executions
                WHERE run_id=@run AND provider_tool_name=@tool;
                """, connection))
            {
                command.Parameters.AddWithValue("tool", tool);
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
                    var generation = result.RootElement.GetProperty("generation");
                    Assert.Equal((1024, 1024, 42), (generation.GetProperty("width").GetInt32(), generation.GetProperty("height").GetInt32(), generation.GetProperty("seed").GetInt64()));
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
                    Assert.Equal(tool switch { ImageEditTool.Name => "edited.png", ImageUpscaleTool.Name => "upscaled.png", _ => "generated.png" }, reader.GetString(0));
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
                "SELECT id FROM tool_executions WHERE run_id=@run AND provider_tool_name=@tool", connection);
            toolIdQuery.Parameters.AddWithValue("tool", tool);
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

    private sealed class StubImageGenerationProvider(byte[] bytes, MediaMemoryGate memory) : IProviderPlugin, IProviderImageGenerationCapability
    {
        internal List<Guid> Providers { get; } = [];
        internal List<ProviderImageGenerationRequest> Requests { get; } = [];
        internal List<ProviderImageUpscaleRequest> Upscales { get; } = [];
        internal long HeldMemory { get; private set; }
        public ProviderPluginDescriptor Descriptor { get; } = new(
            "test-image-generation", "Test image generation", ProviderCapabilities.ImageGeneration, []);
        public Task<ProviderGeneratedImage> GenerateAsync(
            ProviderConfig provider, ProviderImageGenerationRequest request, CancellationToken cancellationToken)
        {
            Providers.Add(provider.Id);
            Requests.Add(request);
            HeldMemory = memory.HeldBytes;
            return Task.FromResult(new ProviderGeneratedImage(bytes, "image/png", 1024, 1024, 42));
        }
        public Task<ProviderGeneratedImage> UpscaleAsync(
            ProviderConfig provider, ProviderImageUpscaleRequest request, CancellationToken cancellationToken)
        {
            Providers.Add(provider.Id);
            Upscales.Add(request);
            HeldMemory = memory.HeldBytes;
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
        public Task ImageEditResolvesWorkspaceSourceWithoutEchoingItsBytes() => VerifyImageGenerationAsync(true, tool: ImageEditTool.Name);

        [PostgreSqlFact]
        public Task ImageUpscaleAttachesTheEnlargedImage() => VerifyImageGenerationAsync(true, tool: ImageUpscaleTool.Name);
    }
}
