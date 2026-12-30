using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ClaudeCodeProtocolTests
{
    [Fact]
    public void NativeCatalogPreservesPerModelEffortsAndSuppressesSynthesizedCustomGuarantees()
    {
        var catalog = Catalog(new
        {
            value = "opus",
            resolvedModel = "claude-opus-5-5",
            displayName = "Opus",
            description = "Native recognized model",
            supportsEffort = true,
            supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" }
        }, new
        {
            value = "claude-opus-4-6",
            resolvedModel = "claude-opus-4-6",
            displayName = "Opus 4.6",
            description = "Older native recognized model",
            supportsEffort = true,
            supportedEffortLevels = new[] { "low", "medium", "high", "max" }
        }, new { value = "haiku-old", displayName = "Haiku", description = "Native no-effort model" }, new
        {
            value = "unknown",
            displayName = "unknown",
            description = "Custom model",
            supportsEffort = true,
            supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" }
        });
        Assert.Equal(5, catalog.Models[0].Efforts!.Count);
        Assert.DoesNotContain("xhigh", catalog.Models[1].Efforts!);
        Assert.Null(catalog.Models[2].Efforts);
        Assert.Null(catalog.Models[3].Efforts);
        Assert.False(catalog.Models[3].Qualified);
        Assert.Equal(catalog.Models[0], ClaudeCodeProtocol.Selected(catalog, "claude-opus-5-5"));
    }

    // 1920x1080 reaches Claude 4.7 and later as it is; the CLI shrinks what is over 2,000 pixels for every model.
    [Theory]
    [InlineData("claude-opus-5-5", 1920)]
    [InlineData("claude-opus-4-7", 1920)]
    [InlineData("claude-sonnet-5[1m]", 1920)]
    [InlineData("claude-haiku-4-5-20251001", 1456)]
    [InlineData("claude-opus-4-6", 1456)]
    [InlineData("claude-sonnet-4-20250514", 1456)]
    [InlineData("claude-3-5-haiku-20241022", 1456)]
    [InlineData("default", 1456)]
    public void APictureIsLimitedToWhatItsModelSeesUnchanged(string model, int width)
    {
        var limits = ClaudeCodeProtocol.ImagePixels(model);
        Assert.Equal(width == 1920, limits.Fits(1920, 1080));
        Assert.Equal(width == 1920 ? 2000 : 1456, limits.Largest(1920, 1080).Width);
        Assert.False(limits.Fits(2560, 1440));
    }

    // The pinned version, so each malformed row fails for its model facts.
    private const string PinnedCatalogPrefix = "{\"claude_code_version\":\"" + ClaudeCodeSettings.NativeVersion + "\",";

    [Theory]
    [InlineData("{\"claude_code_version\":\"2.1.295\",\"models\":[{}]}")]
    [InlineData("{\"claude_code_version\":\"2.1.296\",\"models\":[{\"value\":\"a\",\"displayName\":\"a\",\"description\":\"a\"}]}")]
    [InlineData(PinnedCatalogPrefix + "\"models\":[]}")]
    [InlineData(PinnedCatalogPrefix + "\"models\":[{\"value\":\"a\",\"displayName\":\"a\",\"description\":\"a\",\"supportsEffort\":true}]}")]
    [InlineData(PinnedCatalogPrefix + "\"models\":[{\"value\":\"a\",\"displayName\":\"a\",\"description\":\"a\",\"supportsEffort\":true,\"supportedEffortLevels\":[\"high\",\"high\"]}]}")]
    [InlineData(PinnedCatalogPrefix + "\"models\":[{\"value\":\"a\",\"displayName\":\"a\",\"description\":\"a\",\"supportsEffort\":true,\"supportedEffortLevels\":[\"off\"]}]}")]
    public void MalformedNativeModelFactsFailClosed(string json) =>
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.Catalog(JsonSerializer.Deserialize<JsonElement>(json)));

    [Theory]
    [InlineData("data:image/png;base64,A=AA")]
    [InlineData("data:image/png;base64,====")]
    [InlineData("data:image/png;base64,AAA")]
    [InlineData("data:image/png;base64,éééé")]
    [InlineData("data:image/svg+xml;base64,AAAA")]
    [InlineData("https://example.invalid/image.png")]
    public void NativeImagesRejectInvalidBoundaryEncoding(string data) =>
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.Image(new(data)));

    [Fact]
    public void NativeImageProjectionPreservesBytesAndMimeWithoutMixingPixelsIntoText()
    {
        var value = JsonSerializer.SerializeToElement(ClaudeCodeProtocol.Image(new("data:image/png;base64,AQID")));
        Assert.Equal("image", value.GetProperty("type").GetString());
        Assert.Equal("image/png", value.GetProperty("mimeType").GetString());
        Assert.Equal("AQID", value.GetProperty("data").GetString());
    }

    [Fact]
    public void Utf8OutputAdmissionCountsEncodedBytesIncrementally()
    {
        var output = new StringBuilder();
        var bytes = 0;
        ClaudeCodeProtocol.Append(output, "é", ref bytes, 4);
        ClaudeCodeProtocol.Append(output, "é", ref bytes, 4);
        Assert.Equal(4, bytes);
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.Append(output, "x", ref bytes, 4));
        Assert.Equal("éé", output.ToString());
    }

    [Fact]
    public void NativeAuthenticationExitStatusMustMatchItsStructuredResult()
    {
        var value = JsonSerializer.SerializeToElement(new { loggedIn = false, authMethod = "none" });
        Assert.False(ClaudeCodeProtocol.Authentication(value, 1).Authenticated);
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.Authentication(value, 0));
    }

    [Fact]
    public void HarnessPromptUsageIncludesBothNativeCacheSubtotals()
    {
        var usage = ClaudeCodeProtocol.TurnUsage(JsonSerializer.SerializeToElement(new
        { input_tokens = 160, cache_read_input_tokens = 40, cache_creation_input_tokens = 60, output_tokens = 24 }));
        Assert.Equal(260, usage.PromptTokens);
        Assert.Equal(40, usage.CachedPromptTokens);
        Assert.Equal(60, usage.CacheWritePromptTokens);
        Assert.Null(usage.ContextTokens);
    }

    [Fact]
    public void NativeUsageOverflowFailsWithoutWrappingCounters() =>
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.TurnUsage(JsonSerializer.SerializeToElement(new
        { input_tokens = long.MaxValue, cache_read_input_tokens = 1, cache_creation_input_tokens = 0, output_tokens = 0 })));

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"1\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public void MalformedNativeUsageCountersKeepTheirProtocolFailureClassification(string scalar) =>
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.TurnUsage(JsonSerializer.Deserialize<JsonElement>(
            "{\"input_tokens\":" + scalar + ",\"output_tokens\":0,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0}")));

    [Theory]
    [InlineData("{\"jsonrpc\":\"1.0\",\"id\":1}")]
    [InlineData("{\"jsonrpc\":\"2.0\"}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":null}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":{}}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":[]}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1.01}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1e-400}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1e100}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1.0}")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":-1}")]
    public void InvalidMcpRequestIdentityIsRejectedBeforeDispatch(string json) =>
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.McpRequestIdentity(JsonSerializer.Deserialize<JsonElement>(json), "tools/call"));

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("1000")]
    [InlineData("\"native-id\"")]
    public void ValidNativeMcpStringAndIntegerIdentitiesRemainSupported(string id) =>
        Assert.NotNull(ClaudeCodeProtocol.McpRequestIdentity(JsonSerializer.Deserialize<JsonElement>("{\"jsonrpc\":\"2.0\",\"id\":" + id + "}"), "tools/call"));

    [Fact]
    public void McpNotificationsHaveNoNestedResponseIdentity()
    {
        Assert.Null(ClaudeCodeProtocol.McpRequestIdentity(JsonSerializer.Deserialize<JsonElement>("{\"jsonrpc\":\"2.0\"}"), "notifications/initialized"));
        Assert.Throws<ProviderProtocolException>(() => ClaudeCodeProtocol.McpRequestIdentity(JsonSerializer.Deserialize<JsonElement>("{\"jsonrpc\":\"2.0\",\"id\":0}"), "notifications/initialized"));
    }

    [Fact]
    public void UnsupportedNumericIdsCannotCollapseAcrossDoublePrecision()
    {
        static string Identity(string text) => ClaudeCodeProtocol.McpIdentity(JsonSerializer.Deserialize<JsonElement>(text));
        Assert.Throws<ProviderProtocolException>(() => Identity("9007199254740992"));
        Assert.Throws<ProviderProtocolException>(() => Identity("9007199254740993"));
    }

    [Fact]
    public async Task CancellationRetirementPinsAnAlreadyRunningCallback()
    {
        var signal = new OwnedCancellationSignal();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        using var registration = signal.Token.Register(() =>
        {
            Interlocked.Increment(ref count);
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
        });
        var cancellation = Task.Run(signal.Cancel);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        signal.Dispose();
        Assert.False(cancellation.IsCompleted);
        release.SetResult();
        await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Run(signal.Cancel);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task CancellationScheduledAfterRetirementIsAnExplicitNoOp()
    {
        var signal = new OwnedCancellationSignal();
        var count = 0;
        using var registration = signal.Token.Register(() => count++);
        signal.Dispose();
        await Task.Run(signal.Cancel);
        Assert.Equal(0, count);
    }

    // The skip decision for --verbose echoes against the document path it replaces (oracle): a frame is skipped
    // only when parsing it as a document succeeds and finds the type "user"; every other frame goes to that parse.
    [Theory]
    [InlineData("""{"type":"user","message":{"role":"user","content":[{"type":"tool_result","content":[{"type":"image","source":{"data":"AQID"}}]}]},"session_id":"s"}""", true)]
    [InlineData("""  {"type" : "user", "message": [1, 2.5e3, null, true, {"a": "é"}]}  """, true)]
    [InlineData("""{"type":"user","type":"user"}""", true)]
    [InlineData("""{"message":{"type":"assistant"},"type":"user"}""", true)]
    [InlineData("""{"type":"user","type":"assistant"}""", false)]
    [InlineData("""{"type":"assistant","type":"user"}""", false)]
    [InlineData("""{"type":"assistant","message":{"role":"assistant"}}""", false)]
    [InlineData("""{"type":"control_request","request":{"type":"user"}}""", false)]
    [InlineData("""{"message":{"type":"user"}}""", false)]
    [InlineData("""{"type":1}""", false)]
    [InlineData("""{"type":"user",}""", false)]
    [InlineData("""{"type":"user"} {}""", false)]
    [InlineData("""{"type":"user"/*c*/}""", false)]
    [InlineData("""{"type":"user","message":{"content":"unterminated}""", false)]
    [InlineData("""{"type":"user","message":"\x"}""", false)]
    [InlineData("""["type","user"]""", false)]
    [InlineData("\"user\"", false)]
    [InlineData("", false)]
    public void UserEchoesAreSkippedOnlyWhereTheDocumentParseFindsAUserFrame(string frame, bool skipped)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        Assert.Equal(skipped, ClaudeCodeProtocol.IsUserEcho(bytes));
        if (skipped) Assert.Equal("user", DocumentType(bytes));
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void UserEchoDepthBoundIsTheDocumentParseBound(int depth, bool skipped)
    {
        // The root object is depth 1; nested arrays fill the rest.
        var bytes = Encoding.UTF8.GetBytes("""{"type":"user","m":""" + new string('[', depth - 1) + new string(']', depth - 1) + "}");
        Assert.Equal(skipped, ClaudeCodeProtocol.IsUserEcho(bytes));
        if (skipped) Assert.Equal("user", DocumentType(bytes));
        else Assert.ThrowsAny<JsonException>(() => DocumentType(bytes));
    }

    private static string DocumentType(byte[] frame)
    {
        using var document = JsonDocument.Parse(frame, ClaudeCodeProtocol.FrameOptions);
        return ClaudeCodeProtocol.String(document.RootElement, "type", 100);
    }

    private static ClaudeCodeCatalog Catalog(params object[] models) => ClaudeCodeProtocol.Catalog(
        JsonSerializer.SerializeToElement(new { claude_code_version = ClaudeCodeSettings.NativeVersion, models }));
}
