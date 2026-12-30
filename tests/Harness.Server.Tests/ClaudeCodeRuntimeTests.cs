using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ClaudeCodeRuntimeTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

    [Fact]
    public async Task ActualNativeRuntimeAdvertisesAndExecutesEveryHarnessToolBoundary()
    {
        await using var fixture = await NativeFixture.CreateAsync();
        var tools = HarnessToolCatalog.All.Count;
        fixture.ToolsToCall = tools;
        var calls = new List<HarnessToolCall>();
        var ordered = new List<string>();
        var steps = new List<string?>();
        var streamed = new StringBuilder();
        var result = await fixture.Runtime.ExecuteAsync(fixture.Provider, new(
            [HarnessMessage.Instruction("Harness fixture policy"), HarnessMessage.User("/clear @/etc/hosts Synthetic test context only.")],
            fixture.Provider.Model, Tools: HarnessToolCatalog.All, ReasoningEffort: "high",
            OrderedToolCallback: (invocation, _) =>
            {
                calls.Add(invocation.Call);
                steps.Add(invocation.Step);
                ordered.AddRange(invocation.PrecedingOutput.Select(output => output.Content));
                return Task.FromResult(new HarnessToolResult("Synthetic receipt for " + invocation.Call.Name,
                    invocation.Call.Name == "media_view", Image: invocation.Call.Name == "media_view" ? new("data:image/png;base64," + Png) : null));
            }, ContentDeltaCallback: text => { streamed.Append(text); return ValueTask.CompletedTask; }), CancellationToken.None);

        Assert.Equal(tools, calls.Count);
        Assert.Equal(HarnessToolCatalog.All.Select(tool => tool.Name).Order(), calls.Select(call => call.Name).Order());
        Assert.Equal(tools, calls.Select(call => call.CallId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(calls, call => Assert.StartsWith("toolu_fixture_", call.CallId));
        // Every call of one response names that response as its step.
        Assert.Equal("msg_fixture_1", Assert.Single(steps.Distinct()));
        Assert.Equal("Before tools.", Assert.Single(ordered));
        Assert.Equal("Before tools.After tools.", result.AssistantContent);
        Assert.Equal(result.AssistantContent, streamed.ToString());
        Assert.Equal("After tools.", Assert.Single(result.OrderedOutput!).Content);
        Assert.Empty(result.ToolCalls);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Null(result.Usage.ContextTokens);
        Assert.Equal(160, result.Usage.PromptTokens);
        Assert.Equal(2, fixture.Requests.Count);
        var request = fixture.Requests[0];
        Assert.Equal("high", request.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Contains("/clear @/etc/hosts", request.GetProperty("messages").GetRawText());
        var advertised = request.GetProperty("tools").EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!);
        Assert.Equal(tools, advertised.Count);
        foreach (var definition in HarnessToolCatalog.All)
        {
            var native = advertised[ClaudeCodeProtocol.ToolPrefix + definition.Name];
            Assert.Equal(definition.Description, native.GetProperty("description").GetString());
            Assert.True(JsonElement.DeepEquals(definition.InputSchema, native.GetProperty("input_schema")));
        }
        var receipts = fixture.Requests[1].GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(message => message.GetProperty("content").EnumerateArray())
            .Where(block => block.GetProperty("type").GetString() == "tool_result").ToArray();
        Assert.Equal(tools, receipts.Length);
        Assert.Equal(tools - 1, receipts.Count(receipt => receipt.TryGetProperty("is_error", out var failed) && failed.GetBoolean()));
        Assert.Single(receipts, receipt => receipt.GetProperty("content").ValueKind == JsonValueKind.Array
            && receipt.GetProperty("content").EnumerateArray().Any(block => block.GetProperty("type").GetString() == "image"));
    }

    [Fact]
    public async Task ActualNativeRuntimeAdvertisesADescriptionAtHarnessBoundWhole()
    {
        // The native CLI cuts SDK-server tool descriptions at 4096 characters by default; an MCP
        // definition fitted to Harness's bound must reach the model whole.
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.ToolsToCall = 0;
        var body = new StringBuilder("[MCP server 'fixture'; third-party description] ");
        for (var line = 0; body.Length < ClaudeCodeProtocol.MaxToolDescriptionLength; line++)
            body.Append("Paragraph ").Append(line).Append(" of a long synthetic description.\n");
        const string end = "Final sentence.";
        var description = body.ToString(0, ClaudeCodeProtocol.MaxToolDescriptionLength - end.Length) + end;
        Assert.Equal(ClaudeCodeProtocol.MaxToolDescriptionLength, description.Length);
        using var schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}");
        var tool = new HarnessToolDefinition("mcp_fixture_long", description, schema.RootElement.Clone());
        await fixture.Runtime.ExecuteAsync(fixture.Provider, new([HarnessMessage.User("Synthetic long description.")],
            fixture.Provider.Model, Tools: [tool], OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("unused", false))),
            CancellationToken.None);
        var advertised = Assert.Single(Assert.Single(fixture.Requests).GetProperty("tools").EnumerateArray(),
            native => native.GetProperty("name").GetString() == ClaudeCodeProtocol.ToolPrefix + tool.Name);
        Assert.Equal(description, advertised.GetProperty("description").GetString());
    }

    [Fact]
    public async Task ActualNativeRequestInactivityPausesWhileCoreOwnsAToolCallback()
    {
        await using var fixture = await NativeFixture.CreateAsync();
        var provider = fixture.Provider with { RequestTimeout = TimeSpan.FromSeconds(2) };
        fixture.ToolsToCall = 1;
        var result = await fixture.Runtime.ExecuteAsync(provider, new([HarnessMessage.User("Synthetic slow tool.")],
            provider.Model, Tools: [HarnessToolCatalog.All[0]], OrderedToolCallback: async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4), token);
                return new("Synthetic completed receipt.", true);
            }), CancellationToken.None);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public async Task EveryAdvertisedNativeEffortReachesTheSelectedModel(string effort)
    {
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.ToolsToCall = 0;
        await fixture.Runtime.ExecuteAsync(fixture.Provider, new([HarnessMessage.User("Synthetic effort selection.")],
            fixture.Provider.Model, ReasoningEffort: effort), CancellationToken.None);
        Assert.Equal(effort, Assert.Single(fixture.Requests).GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task ActualNativeResumePreservesHistoryAndRestoresDefaultEffortPolicy()
    {
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.ToolsToCall = 1;
        const string freshPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYPgPAAEDAQAIicLsAAAAAElFTkSuQmCC";
        var first = await fixture.Runtime.ExecuteAsync(fixture.Provider, new(
            [HarnessMessage.Instruction("Original Harness policy."), HarnessMessage.User("Initial request.")],
            fixture.Provider.Model, Tools: [HarnessToolCatalog.All[0]], ReasoningEffort: "high",
            OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("Already performed synthetic action.", true,
                Image: new("data:image/png;base64," + Png)))), CancellationToken.None);
        var next = await fixture.Runtime.ExecuteAsync(fixture.Provider, new(
            [HarnessMessage.User("Initial request."),
             HarnessMessage.Assistant("Before tools.", [new("toolu_fixture_0", HarnessToolCatalog.All[0].Name, "{}")]),
             HarnessMessage.ToolResult("toolu_fixture_0", "Already performed synthetic action.", new("data:image/png;base64," + Png)),
             HarnessMessage.Assistant("After tools."), HarnessMessage.User("Follow-up request."),
             HarnessMessage.Assistant(null, [new("fresh_media", "media_view", "{}")]),
             HarnessMessage.ToolResult("fresh_media", "Fresh current-turn media observation.", new("data:image/png;base64," + freshPng))],
            fixture.Provider.Model, ContinuationId: first.ContinuationId,
            ContinuationScope: await fixture.Runtime.GetContinuationScopeAsync(fixture.Provider, CancellationToken.None)), CancellationToken.None);
        Assert.Equal(first.ContinuationId, next.ContinuationId);
        Assert.Equal(3, fixture.Requests.Count);
        var resumed = fixture.Requests[2];
        Assert.Contains("Original Harness policy.", resumed.GetProperty("system").GetRawText());
        Assert.Contains("Already performed synthetic action.", resumed.GetProperty("messages").GetRawText());
        Assert.Contains("Follow-up request.", resumed.GetProperty("messages").GetRawText());
        Assert.Equal("medium", resumed.GetProperty("output_config").GetProperty("effort").GetString());
        var images = resumed.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
            .SelectMany(message => message.GetProperty("content").EnumerateArray())
            .SelectMany(block => block.GetProperty("type").GetString() == "tool_result"
                && block.GetProperty("content").ValueKind == JsonValueKind.Array
                ? block.GetProperty("content").EnumerateArray().ToArray() : [block])
            .Where(block => block.GetProperty("type").GetString() == "image")
            .Select(block => block.GetProperty("source").GetProperty("data").GetString()).ToArray();
        Assert.Equal([Png, freshPng], images);
    }

    private static object Text(string text) => new { type = "text", text };
    private static object ToolUse(string id, string name, string json = "{}") => new { type = "tool_use", id, name, json };

    // What a request says, without the cache marks that move with its end.
    private static string[] Said(JsonElement request) => [.. request.GetProperty("messages").EnumerateArray().Select(message =>
        message.GetProperty("role").GetString() + ": " + (message.GetProperty("content") is { ValueKind: JsonValueKind.Array } blocks
            ? string.Concat(blocks.EnumerateArray().Select(block => string.Join(' ', block.EnumerateObject().Where(property => property.Name != "cache_control")
                .Select(property => property.Value.GetRawText())))) : JsonSerializer.Serialize("text") + " " + message.GetProperty("content").GetRawText()))];

    // The point of the kept session: after a Stop the next request starts with all that was sent, and the reply that was cut is in it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoppedNativeTurnGoesOnInItsSession(bool duringATool)
    {
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.MaximumRequests = 4;
        var tool = ClaudeCodeProtocol.ToolPrefix + HarnessToolCatalog.All[0].Name;
        fixture.Script = request => request switch
        {
            1 => ([Text("Before the tool."), ToolUse("toolu_one", tool)], false),
            2 => duringATool ? ([ToolUse("toolu_two", tool)], false) : ([Text("The first half of a reply")], true),
            _ => ([Text("Done.")], false)
        };
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var stopped = await Assert.ThrowsAsync<ClaudeCodeStreamCancellation>(() => fixture.Runtime.ExecuteAsync(fixture.Provider, new(
            [HarnessMessage.Instruction("Policy."), HarnessMessage.User("First request.")], fixture.Provider.Model, Tools: [HarnessToolCatalog.All[0]],
            OrderedToolCallback: async (_, token) =>
            {
                if (++calls == 1) return new("The first receipt.", true);
                await stop.CancelAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Unreachable.");
            },
            ContentDeltaCallback: async text => { if (text.Contains("first half", StringComparison.Ordinal)) await stop.CancelAsync(); }), stop.Token));

        var kept = Assert.IsType<NativeKeptTurn>(stopped.PartialTurn.Kept);
        Assert.Equal(1, kept.AnsweredCalls);
        Assert.NotNull(kept.NativeTurnId);
        if (!duringATool) Assert.EndsWith("The first half of a reply", stopped.PartialTurn.Content, StringComparison.Ordinal);
        var next = await fixture.Runtime.ExecuteAsync(fixture.Provider, new([HarnessMessage.User("Second request.")], fixture.Provider.Model,
            Tools: [HarnessToolCatalog.All[0]], ContinuationId: kept.ContinuationId,
            ContinuationScope: await fixture.Runtime.GetContinuationScopeAsync(fixture.Provider, CancellationToken.None),
            OrderedToolCallback: (_, _) => throw new InvalidOperationException("No call.")), CancellationToken.None);

        Assert.Equal(kept.ContinuationId, next.ContinuationId);
        var (last, resumed) = (fixture.Requests[1], fixture.Requests[2]);
        Assert.Equal(last.GetProperty("system").GetRawText(), resumed.GetProperty("system").GetRawText());
        Assert.Equal(last.GetProperty("tools").GetRawText(), resumed.GetProperty("tools").GetRawText());
        var (before, after) = (Said(last), Said(resumed));
        Assert.Equal(before, after[..before.Length]);
        Assert.Contains("Second request.", after[^1], StringComparison.Ordinal);
        Assert.Contains(duringATool ? "toolu_two" : "The first half of a reply", string.Concat(after[before.Length..]), StringComparison.Ordinal);
    }

    // Calls that Claude Code answers itself are recorded with its words, and a repeated ID is a call like any other.
    [Fact]
    public async Task BadCallsDoNotEndANativeTurn()
    {
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.MaximumRequests = 4;
        var tool = ClaudeCodeProtocol.ToolPrefix + HarnessToolCatalog.All[0].Name;
        fixture.Script = request => request switch
        {
            1 => ([ToolUse("toolu_a", "Bash"), ToolUse("toolu_b", tool, "{bad")], false),
            2 => ([ToolUse("toolu_c", tool, "[1]")], false),
            3 => ([ToolUse("toolu_c", tool)], false),
            _ => ([Text("Done.")], false)
        };
        var calls = new List<HarnessToolCall>();
        var result = await fixture.Runtime.ExecuteAsync(fixture.Provider, new([HarnessMessage.User("Work.")], fixture.Provider.Model,
            Tools: [HarnessToolCatalog.All[0]], OrderedToolCallback: (invocation, _) =>
            {
                calls.Add(invocation.Call);
                return Task.FromResult(new HarnessToolResult("Receipt.", true));
            }), CancellationToken.None);

        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Equal(["Bash", HarnessToolCatalog.All[0].Name, HarnessToolCatalog.All[0].Name, HarnessToolCatalog.All[0].Name], calls.Select(call => call.Name));
        Assert.Equal([true, true, false, false], calls.Select(call => call.Refusal is not null));
        Assert.Contains("Bash", calls[0].Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("tool_use_error", calls[0].Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActualNativeCheckpointInterruptStopsBeforeAnotherModelRequest()
    {
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.ToolsToCall = 1;
        var result = await fixture.Runtime.ExecuteAsync(fixture.Provider, new([HarnessMessage.User("Synthetic checkpoint.")],
            fixture.Provider.Model, Tools: [HarnessToolCatalog.All[0]],
            OrderedToolCallback: (_, _) => Task.FromResult(new HarnessToolResult("Synthetic checkpoint completed.", true, ContextCheckpointRequested: true))), CancellationToken.None);
        Assert.True(result.ContextCheckpoint);
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task AccountGenerationAndForeignScopePreventResumeBeforeAnyProcessStarts()
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Claude fixture", "claude-code", null, "sonnet",
            TimeSpan.FromSeconds(5), true, 0);
        var home = Path.Combine(Path.GetTempPath(), "harness-claude-scope-" + Guid.NewGuid().ToString("N"));
        var admission = new ClaudeCodeAccountAdmission();
        await using var runtime = new ClaudeCodeRuntime(new("/missing/claude", home, ClaudeCodeSettings.DefaultRequiredVersion), new FixtureAccount(), admission);
        var previous = await runtime.GetContinuationScopeAsync(provider, CancellationToken.None);
        using (await admission.AcquireExclusiveAsync(CancellationToken.None))
        { admission.BeginManagedLogin(); admission.CompleteManagedLogin(); }
        Assert.NotEqual(previous, await runtime.GetContinuationScopeAsync(provider, CancellationToken.None));
        var request = new HarnessTurnRequest([HarnessMessage.User("Must not spawn.")], provider.Model,
            ContinuationId: Guid.NewGuid().ToString("D"), ContinuationScope: previous);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => runtime.ExecuteAsync(provider, request, CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => runtime.ExecuteAsync(provider,
            request with { ContinuationId = null }, CancellationToken.None));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => runtime.ExecuteAsync(provider,
            request with { ContinuationScope = null }, CancellationToken.None));
        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public async Task FourConcurrentNativeRuntimeToolAndMediaRunsCaptureTheirResourceEnvelope()
    {
        await using var fixture = await NativeFixture.CreateAsync();
        fixture.ToolsToCall = 1;
        fixture.MaximumRequests = 8;
        var screenshot = SyntheticScreenshot();
        var conversation = string.Concat(Enumerable.Repeat("Synthetic settled conversation with a completed action and its observation.\n", 900));
        var receipt = string.Concat(Enumerable.Repeat("Synthetic tool output row with bounded text.\n", 750));
        var stopped = new CancellationTokenSource();
        var samples = new List<object>();
        long? peak = null;
        var timer = Stopwatch.StartNew();
        var sampled = SampleAsync();
        try
        {
            var tasks = Enumerable.Range(0, 4).Select(index => fixture.Runtime.ExecuteAsync(fixture.Provider,
                new([HarnessMessage.User(conversation + "Concurrent synthetic request " + index)], fixture.Provider.Model,
                    Tools: [HarnessToolCatalog.All[0]], OrderedToolCallback: async (_, token) =>
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                        return new(receipt, true, Image: new(screenshot));
                    }), CancellationToken.None)).ToArray();
            var results = await Task.WhenAll(tasks);
            Assert.Equal(4, results.Select(result => result.ContinuationId).Distinct().Count());
            Assert.Equal(8, fixture.Requests.Count);
        }
        finally
        {
            await stopped.CancelAsync();
            await sampled;
            var evidence = Environment.GetEnvironmentVariable("HARNESS_TEST_CLAUDE_RESOURCE_EVIDENCE");
            if (!string.IsNullOrEmpty(evidence))
            {
                var screenshotArtifact = Path.ChangeExtension(evidence, ".png");
                File.WriteAllBytes(screenshotArtifact, Convert.FromBase64String(screenshot["data:image/png;base64,".Length..]));
                File.WriteAllText(evidence, JsonSerializer.Serialize(new
                {
                    scenario = "Four concurrent actual native CLI/runtime runs,1920x1080 synthetic screenshot,500ms callback pause",
                    vendorInference = false,
                    package = Environment.GetEnvironmentVariable("HARNESS_RELEASE_REVISION"),
                    nativeVersion = ClaudeCodeSettings.DefaultRequiredVersion,
                    configuredConcurrency = 4,
                    conversationUtf8Bytes = Encoding.UTF8.GetByteCount(conversation),
                    toolReceiptUtf8Bytes = Encoding.UTF8.GetByteCount(receipt),
                    screenshotDataUrlBytes = Encoding.UTF8.GetByteCount(screenshot),
                    screenshotWidth = 1920,
                    screenshotHeight = 1080,
                    screenshotArtifact = Path.GetFileName(screenshotArtifact),
                    cgroupMemoryMaximum = ReadCgroup("memory.max"),
                    cgroupCpuMaximum = ReadCgroup("cpu.max"),
                    observedPeakCgroupBytes = peak,
                    elapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
                    samples,
                    limit = "Sampled fixture transport/resource observation; no model-output quality or64processcapacity proof."
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            stopped.Dispose();
        }

        async Task SampleAsync()
        {
            try
            {
                while (true)
                {
                    var current = ReadCgroup("memory.current");
                    if (long.TryParse(current, out var bytes)) peak = Math.Max(peak ?? bytes, bytes);
                    samples.Add(new
                    {
                        elapsedMilliseconds = timer?.Elapsed.TotalMilliseconds ?? 0,
                        cgroupMemoryCurrent = current,
                        nativeResidentBytes = fixture.NativeResidentBytes()
                    });
                    await Task.Delay(50, stopped.Token);
                }
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        }
    }

    private static string? ReadCgroup(string name)
    {
        var path = Path.Combine("/sys/fs/cgroup", name);
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch (IOException) { return null; }
    }

    private static string SyntheticScreenshot()
    {
        // PNG3 specifies RGB scanlines, zlib compression, network-byte-order
        // chunks and CRC32. A synthetic page with panels, text bars and a photo
        // region provides a bounded screenshot payload without user data.
        // https://www.w3.org/TR/2025/REC-png-3-20250624/
        const int width = 1920, height = 1080;
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            var photo = new Random(713);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                    for (var channel = 0; channel < 3; channel++)
                    {
                        var pixel = x is >= 640 and < 1280 && y is >= 360 and < 720
                            ? photo.Next(256) : y % 80 < 8 && x % 480 < 400 ? 48 : 232 - channel * 12;
                        row[1 + x * 3 + channel] = checked((byte)pixel);
                    }
                zlib.Write(row);
            }
        }
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 2;
        Chunk("IHDR"u8, header);
        Chunk("IDAT"u8, compressed.ToArray());
        Chunk("IEND"u8, []);
        return "data:image/png;base64," + Convert.ToBase64String(png.ToArray());

        void Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(number, checked((uint)data.Length));
            png.Write(number); png.Write(type); png.Write(data);
            uint crc = uint.MaxValue;
            Update(type); Update(data);
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            png.Write(number);
            void Update(ReadOnlySpan<byte> bytes)
            {
                foreach (var value in bytes)
                {
                    crc ^= value;
                    for (var bit = 0; bit < 8; bit++) crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320;
                }
            }
        }
    }

    [Theory]
    [InlineData("claude-opus-4-6", "xhigh")]
    [InlineData("claude-haiku-4-5", "high")]
    [InlineData("made-up-fixture-model", "high")]
    public async Task ActualSelectedModelEffortAdmissionPrecedesAnyVendorInput(string model, string effort)
    {
        await using var fixture = await NativeFixture.CreateAsync();
        var provider = fixture.Provider with { Model = model };
        await Assert.ThrowsAsync<ClaudeCodeStreamException>(() => fixture.Runtime.ExecuteAsync(provider,
            new([HarnessMessage.User("Must not reach inference.")], model, ReasoningEffort: effort), CancellationToken.None));
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData("completion")]
    [InlineData("thinking")]
    [InlineData("toolchoice")]
    [InlineData("cache")]
    [InlineData("steering")]
    [InlineData("seed")]
    public async Task UnsupportedExplicitControlsFailBeforeStartingAnyProcess(string control)
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Claude fixture", "claude-code", null,
            "sonnet", TimeSpan.FromSeconds(30), true, 0);
        var home = Path.Combine(Path.GetTempPath(), "harness-claude-no-process-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new ClaudeCodeRuntime(new("/missing/claude", home, ClaudeCodeSettings.DefaultRequiredVersion),
            new FixtureAccount(), new ClaudeCodeAccountAdmission());
        var request = new HarnessTurnRequest([HarnessMessage.User("No process.")], provider.Model);
        request = control switch
        {
            "completion" => request with { MaxCompletionTokens = 1 },
            "thinking" => request with { ThinkingTokenBudget = 0 },
            "toolchoice" => request with { ToolChoice = HarnessToolChoice.Required },
            "cache" => request with { PromptCaching = HarnessPromptCaching.NoReuse },
            "steering" => request with { Steering = new EmptySteering() },
            "seed" => request with { SamplingSeed = 7 },
            _ => throw new InvalidOperationException()
        };
        await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() => runtime.ExecuteAsync(provider, request, CancellationToken.None));
        Assert.False(Directory.Exists(home));
    }

    [Fact]
    public void SettingsUseOnePrivateNativeAccountAndExcludeInheritedApiCredentials()
    {
        var home = Path.Combine(Path.GetTempPath(), "harness-claude-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new ClaudeCodeSettings("/usr/local/bin/claude", home, ClaudeCodeSettings.DefaultRequiredVersion);
            var one = settings.StartInfo(["auth", "status"], readEnvironment: name => name == "PATH" ? "/usr/bin:/bin" : "fixture-secret");
            var two = settings.StartInfo(["-p"], readEnvironment: _ => null);
            Assert.Equal(one.Environment["HOME"], two.Environment["HOME"]);
            Assert.Equal(Path.Combine(home, "config"), one.Environment["CLAUDE_CONFIG_DIR"]);
            Assert.Equal(ClaudeCodeProtocol.MaxToolDescriptionLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                one.Environment["CLAUDE_CODE_MAX_MCP_DESCRIPTION_LENGTH"]);
            Assert.False(one.Environment.ContainsKey("ANTHROPIC_API_KEY"));
            Assert.False(one.Environment.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
            Assert.False(one.Environment.ContainsKey("ConnectionStrings__Harness"));
            Assert.False(one.UseShellExecute);
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    private sealed class EmptySteering : IRunSteeringSource
    {
        public async IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        { await Task.CompletedTask; yield break; }
    }

    internal sealed class FixtureAccount : IClaudeCodeAccountService
    {
        public Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderAuthenticationStatus(true, "api_key"));
        public Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Fixture has no login flow.");
        public Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(string loginId, TimeSpan wait, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Fixture has no login flow.");
        public Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(string loginId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Fixture has no login flow.");
        public Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(string loginId, string authorizationCode, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Fixture has no login flow.");
    }

    internal sealed class NativeFixture : IAsyncDisposable
    {
        private readonly HttpListener _http = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly string _directory;
        private readonly Task _server;
        private readonly ConcurrentQueue<JsonElement> _requests = new();
        private int _toolsToCall = 32;
        internal ClaudeCodeRuntime Runtime { get; }
        internal ProviderConfig Provider { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Claude fixture", "claude-code", null,
            "sonnet", TimeSpan.FromSeconds(30), true, 0);
        internal IReadOnlyList<JsonElement> Requests => _requests.ToArray();
        internal int ToolsToCall { get => Volatile.Read(ref _toolsToCall); set => Volatile.Write(ref _toolsToCall, value); }
        internal int MaximumRequests { get; set; } = 3;
        /// <summary>The blocks of each response by its number: text, or a call with its arguments as raw text. A held one never ends.</summary>
        internal Func<int, (object[] Blocks, bool Hold)>? Script { get; set; }

        private NativeFixture(string native)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Native fixture requires the declared Linux provider host.");
            _directory = Path.Combine(Path.GetTempPath(), "harness-claude-native-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            _http.Prefixes.Add($"http://127.0.0.1:{port}/");
            _http.Start();
            var wrapper = Path.Combine(_directory, "native-fixture");
            File.WriteAllText(wrapper, "#!/usr/bin/python3\nimport os,sys\nenv=dict(os.environ)\nenv['ANTHROPIC_API_KEY']='sk-ant-api03-harness-loopback-fixture-only'\nenv['ANTHROPIC_BASE_URL']="
                + JsonSerializer.Serialize($"http://127.0.0.1:{port}") + "\nfd=os.open(" + JsonSerializer.Serialize(Path.Combine(_directory, "native-pids"))
                + ",os.O_WRONLY|os.O_APPEND|os.O_CREAT,0o600)\nos.write(fd,(str(os.getpid())+'\\n').encode())\nos.close(fd)\nos.execve(" + JsonSerializer.Serialize(native)
                + ",[" + JsonSerializer.Serialize(native) + "]+sys.argv[1:],env)\n");
            File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Runtime = new(new(wrapper, Path.Combine(_directory, "home"), ClaudeCodeSettings.DefaultRequiredVersion),
                new FixtureAccount(), new ClaudeCodeAccountAdmission());
            _server = ServeAsync();
        }

        internal static Task<NativeFixture> CreateAsync()
        {
            var native = Environment.GetEnvironmentVariable("HARNESS_TEST_CLAUDE_NATIVE_PATH");
            Assert.SkipWhen(string.IsNullOrEmpty(native), "Set HARNESS_TEST_CLAUDE_NATIVE_PATH to the pinned unmodified " + ClaudeCodeSettings.NativeVersion + " binary for isolated native-loopback tests.");
            Assert.True(Path.IsPathFullyQualified(native));
            return Task.FromResult(new NativeFixture(native!));
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var context = await _http.GetContextAsync().WaitAsync(_stop.Token);
                    if (context.Request.HttpMethod != "POST")
                    { context.Response.StatusCode = 404; context.Response.Close(); continue; }
                    using var body = await JsonDocument.ParseAsync(context.Request.InputStream, cancellationToken: _stop.Token);
                    if (context.Request.RawUrl!.Contains("count_tokens", StringComparison.Ordinal))
                    {
                        await RespondAsync(context, "application/json", "{\"input_tokens\":80}");
                        continue;
                    }
                    var request = body.RootElement.Clone();
                    _requests.Enqueue(request);
                    Assert.True(Requests.Count <= MaximumRequests, "Native fixture exceeded its bounded synthetic round trips.");
                    var returned = request.GetProperty("messages").EnumerateArray()
                        .Where(message => message.GetProperty("content").ValueKind == JsonValueKind.Array)
                        .SelectMany(message => message.GetProperty("content").EnumerateArray())
                        .Any(block => block.GetProperty("type").GetString() == "tool_result");
                    var scripted = Script?.Invoke(Requests.Count);
                    var callTools = !returned && ToolsToCall > 0;
                    var blocks = new List<object> { new { type = "text", text = callTools ? "Before tools." : "After tools." } };
                    if (callTools)
                        blocks.AddRange(request.GetProperty("tools").EnumerateArray().Take(ToolsToCall).Select((tool, index) =>
                            (object)new
                            {
                                type = "tool_use",
                                id = "toolu_fixture_" + index,
                                name = tool.GetProperty("name").GetString(),
                                input = new { }
                            }));
                    if (scripted is { } script)
                    {
                        blocks = [.. script.Blocks];
                        callTools = blocks.Any(block => JsonSerializer.SerializeToElement(block).GetProperty("type").GetString() == "tool_use");
                    }
                    var result = new StringBuilder();
                    void Event(string kind, object value) => result.Append("event: ").Append(kind).Append("\ndata: ")
                        .Append(JsonSerializer.Serialize(value)).Append("\n\n");
                    Event("message_start", new
                    {
                        type = "message_start",
                        message = new
                        {
                            id = "msg_fixture_" + Requests.Count,
                            type = "message",
                            role = "assistant",
                            model = request.GetProperty("model").GetString(),
                            content = Array.Empty<object>(),
                            stop_reason = (string?)null,
                            stop_sequence = (string?)null,
                            usage = new { input_tokens = 80, output_tokens = 1 }
                        }
                    });
                    for (var index = 0; index < blocks.Count; index++)
                    {
                        var block = JsonSerializer.SerializeToElement(blocks[index]);
                        var kind = block.GetProperty("type").GetString();
                        Event("content_block_start", new
                        {
                            type = "content_block_start",
                            index,
                            content_block = kind == "text" ? (object)new { type = "text", text = "" }
                                : new { type = "tool_use", id = block.GetProperty("id").GetString(), name = block.GetProperty("name").GetString(), input = new { } }
                        });
                        Event("content_block_delta", new
                        {
                            type = "content_block_delta",
                            index,
                            delta = kind == "text" ? (object)new { type = "text_delta", text = block.GetProperty("text").GetString() }
                                : new { type = "input_json_delta", partial_json = block.TryGetProperty("json", out var json) ? json.GetString() : "{}" }
                        });
                        if (scripted is { Hold: true } && index == blocks.Count - 1) break;
                        Event("content_block_stop", new { type = "content_block_stop", index });
                    }
                    if (scripted is { Hold: true })
                    {
                        // The client leaves this response when its turn is stopped.
                        context.Response.ContentType = "text/event-stream";
                        context.Response.SendChunked = true;
                        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(result.ToString()), _stop.Token);
                        await context.Response.OutputStream.FlushAsync(_stop.Token);
                        continue;
                    }
                    Event("message_delta", new { type = "message_delta", delta = new { stop_reason = callTools ? "tool_use" : "end_turn", stop_sequence = (string?)null }, usage = new { output_tokens = 12 } });
                    Event("message_stop", new { type = "message_stop" });
                    await RespondAsync(context, "text/event-stream", result.ToString());
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (HttpListenerException) when (_stop.IsCancellationRequested) { }
        }

        internal long NativeResidentBytes()
        {
            var path = Path.Combine(_directory, "native-pids");
            if (!File.Exists(path)) return 0;
            var total = 0L;
            foreach (var line in File.ReadAllLines(path))
                if (int.TryParse(line, out var pid))
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        if (!process.HasExited) total += process.WorkingSet64;
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
            return total;
        }

        private static async Task RespondAsync(HttpListenerContext context, string type, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            context.Response.ContentType = type;
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await _stop.CancelAsync();
            _http.Close();
            await _server;
            _stop.Dispose();
            Directory.Delete(_directory, true);
        }
    }
}
