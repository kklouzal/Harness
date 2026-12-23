using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PlaywrightPageToolTests : IDisposable
{
    // A runtime's tree is its mount: it exists before anything runs.
    private readonly string _workspaceRoot = Directory.CreateDirectory(Path.Combine(
        Path.GetTempPath(), "harness-playwright-tests", Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData("screenshot")]
    [InlineData("video_stop")]
    public void CaptureReceiptPreservesArtifactAndExplicitlyRequiresVisualInput(string action)
    {
        var artifact = JsonSerializer.SerializeToElement(new { path = "artifacts/capture.png" });
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult("succeeded", action, "default", artifact, null)));

        Assert.Equal(artifact.GetRawText(), payload.GetProperty("result").GetRawText());
        Assert.Contains("media_view", payload.GetProperty("guidance").GetString());
        Assert.Contains("have not been supplied", payload.GetProperty("guidance").GetString());
        Assert.False(payload.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("run_code", "failed")]
    [InlineData("evaluate", "timed_out")]
    public void FailedScriptReceiptPreservesCauseAndWarnsAgainstAssumingRollback(
        string action, string status)
    {
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult(status, action, "default", null, "original failure")));

        Assert.Equal(status, payload.GetProperty("status").GetString());
        Assert.Equal("original failure", payload.GetProperty("error").GetString());
        Assert.Contains("may have completed", payload.GetProperty("guidance").GetString());
    }

    [Theory]
    [InlineData("snapshot", "succeeded")]
    [InlineData("run_code", "succeeded")]
    [InlineData("screenshot", "failed")]
    public void UnrelatedReceiptsDoNotAddGuidance(string action, string status)
    {
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult(status, action, "default", null, null)));
        Assert.False(payload.TryGetProperty("guidance", out _));
        // status, action and session: a null result or error is not written.
        Assert.Equal(3, payload.EnumerateObject().Count());
    }

    [Theory]
    [InlineData("{\"action\":\"open\",\"url\":\"\\uD800\"}")]
    [InlineData("{\"action\":\"open\",\"\\uDC00\":true}")]
    [InlineData("{\"action\":\"\\uD800\"}")]
    public void InvalidUnicodeEscapesReturnArgumentError(string json)
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.NotNull(error);
    }

    [Fact]
    public void ValidUnicodeSurrogatePairIsPreserved()
    {
        Assert.True(PlaywrightPageTool.TryParseArguments(
            "{\"action\":\"fill\",\"target\":\"#field\",\"text\":\"\\uD83D\\uDE00\"}",
            out var arguments, out var error));
        Assert.Null(error);
        Assert.Equal("😀", arguments!.Text);
    }

    [Fact]
    public void DefinitionAdvertisesOneCompactBoundedActionTool()
    {
        var schema = PlaywrightPageTool.ToolDefinition.InputSchema;

        Assert.Equal(PlaywrightPageTool.Name, "playwright_page");
        Assert.Equal(44, PlaywrightPageTool.Actions.Length);
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["action"], schema.GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.Equal(
            PlaywrightPageTool.PageActions,
            schema.GetProperty("properties").GetProperty("action").GetProperty("enum")
                .EnumerateArray().Select(value => value.GetString()).ToArray());
        // The three tools split the session's actions exactly, each advertising only its own.
        Assert.Equal(PlaywrightPageTool.Actions.Order(StringComparer.Ordinal), PlaywrightPageTool.PageActions
            .Concat(PlaywrightPageTool.ActActions).Concat(PlaywrightPageTool.InspectActions).Order(StringComparer.Ordinal));
        foreach (var definition in PlaywrightPageTool.Definitions)
            foreach (var action in definition.InputSchema.GetProperty("properties").GetProperty("action").GetProperty("enum").EnumerateArray())
                Assert.Equal(definition.Name, PlaywrightPageTool.ToolOf(action.GetString()!));
        Assert.Equal(PlaywrightPageTool.MaximumSnapshotDepth,
            schema.GetProperty("properties").GetProperty("depth")
                .GetProperty("maximum").GetInt32());
        Assert.Equal(PlaywrightPageTool.MaxResultBytes, 32_768);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(new
        {
            PlaywrightPageTool.ToolDefinition.Name,
            PlaywrightPageTool.ToolDefinition.Description,
            schema = PlaywrightPageTool.ToolDefinition.InputSchema
        }).Length, 1, 5_000);
        Assert.Contains("untrusted", PlaywrightPageTool.ToolDefinition.Description,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(30, schema.GetProperty("properties").GetProperty("idle_minutes").GetProperty("default").GetInt32());
    }

    [Theory]
    [InlineData("{\"action\":\"open\"}", "open")]
    [InlineData("{\"action\":\"open\",\"url\":\"about:blank\"}", "open")]
    [InlineData("{\"action\":\"open\",\"mobile\":true}", "open")]
    [InlineData("{\"action\":\"open\",\"device\":\"iPhone 15\"}", "open")]
    [InlineData("{\"action\":\"goto\",\"url\":\"https://example.com/a?q=1\"}", "goto")]
    [InlineData("{\"action\":\"back\"}", "back")]
    [InlineData("{\"action\":\"forward\"}", "forward")]
    [InlineData("{\"action\":\"reload\"}", "reload")]
    [InlineData("{\"action\":\"find\",\"text\":\"Sign in\"}", "find")]
    [InlineData("{\"action\":\"find\",\"pattern\":\"Sign .+\"}", "find")]
    [InlineData("{\"action\":\"snapshot\",\"target\":\"e4\",\"depth\":2}", "snapshot")]
    [InlineData("{\"action\":\"snapshot\",\"path\":\"artifacts/page.yml\"}", "snapshot")]
    [InlineData("{\"action\":\"click\",\"target\":\"e7\"}", "click")]
    [InlineData("{\"action\":\"double_click\",\"target\":\"e7\",\"button\":\"left\",\"modifiers\":[\"Shift\"]}", "double_click")]
    [InlineData("{\"action\":\"hover\",\"target\":\"e7\"}", "hover")]
    [InlineData("{\"action\":\"fill\",\"target\":\"e8\",\"text\":\"\",\"submit\":true}", "fill")]
    [InlineData("{\"action\":\"type\",\"text\":\"hello\"}", "type")]
    [InlineData("{\"action\":\"press\",\"key\":\"ArrowDown\"}", "press")]
    [InlineData("{\"action\":\"select\",\"target\":\"e2\",\"value\":\"CA\"}", "select")]
    [InlineData("{\"action\":\"check\",\"target\":\"e3\"}", "check")]
    [InlineData("{\"action\":\"uncheck\",\"target\":\"e3\"}", "uncheck")]
    [InlineData("{\"action\":\"drag\",\"target\":\"e3\",\"target2\":\"e4\"}", "drag")]
    [InlineData("{\"action\":\"drop\",\"target\":\"e3\",\"paths\":[\"fixtures/a.txt\"],\"text\":\"hello\",\"content_type\":\"text/plain\"}", "drop")]
    [InlineData("{\"action\":\"upload\",\"paths\":[\"fixtures/a.txt\"]}", "upload")]
    [InlineData("{\"action\":\"dialog_accept\",\"text\":\"answer\"}", "dialog_accept")]
    [InlineData("{\"action\":\"dialog_dismiss\"}", "dialog_dismiss")]
    [InlineData("{\"action\":\"resize\",\"width\":1280,\"height\":720}", "resize")]
    [InlineData("{\"action\":\"tab_new\",\"url\":\"about:blank\"}", "tab_new")]
    [InlineData("{\"action\":\"tab_select\",\"index\":0}", "tab_select")]
    [InlineData("{\"action\":\"tab_close\"}", "tab_close")]
    [InlineData("{\"action\":\"screenshot\",\"path\":\"artifacts/page.png\",\"full_page\":true}", "screenshot")]
    [InlineData("{\"action\":\"screenshot\",\"path\":\"artifacts/page.jpg\"}", "screenshot")]
    [InlineData("{\"action\":\"pdf\",\"path\":\"artifacts/page.pdf\"}", "pdf")]
    [InlineData("{\"action\":\"state_save\",\"path\":\"artifacts/auth.json\"}", "state_save")]
    [InlineData("{\"action\":\"state_load\",\"path\":\"artifacts/auth.json\"}", "state_load")]
    [InlineData("{\"action\":\"console\",\"level\":\"warning\",\"clear\":true}", "console")]
    [InlineData("{\"action\":\"requests\",\"filter\":\"/api/\",\"include_static\":true}", "requests")]
    [InlineData("{\"action\":\"request\",\"index\":1,\"path\":\"artifacts/request.txt\"}", "request")]
    [InlineData("{\"action\":\"route\",\"pattern\":\"**/api/users\",\"status_code\":201,\"text\":\"[]\",\"content_type\":\"application/json\"}", "route")]
    [InlineData("{\"action\":\"routes\"}", "routes")]
    [InlineData("{\"action\":\"unroute\",\"pattern\":\"**/api/users\"}", "unroute")]
    [InlineData("{\"action\":\"network\",\"state\":\"offline\"}", "network")]
    [InlineData("{\"action\":\"evaluate\",\"code\":\"() => document.title\"}", "evaluate")]
    [InlineData("{\"action\":\"run_code\",\"code\":\"async page => await page.title()\"}", "run_code")]
    [InlineData("{\"action\":\"trace_start\"}", "trace_start")]
    [InlineData("{\"action\":\"trace_stop\"}", "trace_stop")]
    [InlineData("{\"action\":\"video_start\",\"path\":\"artifacts/demo.webm\",\"width\":800,\"height\":600}", "video_start")]
    [InlineData("{\"action\":\"video_stop\"}", "video_stop")]
    [InlineData("{\"action\":\"status\",\"session\":\"research_2\"}", "status")]
    [InlineData("{\"action\":\"close\"}", "close")]
    public void ValidActionsParseToNormalizedArguments(string json, string action)
    {
        Assert.True(PlaywrightPageTool.TryParseArguments(
            json, out var arguments, out var error), error);

        Assert.Equal(action, arguments!.Action);
        Assert.Equal(
            arguments.Action == "snapshot" && json.Contains("\"depth\":2", StringComparison.Ordinal)
                ? 2
                : PlaywrightPageTool.DefaultSnapshotDepth,
            arguments.Depth);
        Assert.Null(error);
    }

    // The three tools share one parser: an error names the tool that was called, and a refused extension names the accepted ones.
    [Fact]
    public void ErrorsNameTheCalledToolAndTheAcceptedPathExtensions()
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(PlaywrightPageTool.InspectName,
            """{"action":"screenshot","path":"shots/page.gif"}""", out _, out var error));
        Assert.Equal("playwright_inspect action 'screenshot' does not accept the file extension in 'path'; use .png, .jpg, .jpeg, .webp.", error);
        Assert.False(PlaywrightPageTool.TryParseArguments(PlaywrightPageTool.Name, """{"action":"goto"}""", out _, out error));
        Assert.StartsWith("playwright_page action 'goto' requires 'url'.", error);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not-json")]
    [InlineData("{\"action\":\"unknown\"}")]
    [InlineData("{\"action\":\"goto\"}")]
    [InlineData("{\"action\":\"find\",\"text\":\"  \"}")]
    [InlineData("{\"action\":\"find\",\"text\":\"unsafe\\u0000text\"}")]
    [InlineData("{\"action\":\"find\",\"text\":\"a\",\"pattern\":\"a\"}")]
    [InlineData("{\"action\":\"click\"}")]
    [InlineData("{\"action\":\"click\",\"target\":\"e1\",\"modifiers\":[\"Shift\",\"Shift\"]}")]
    [InlineData("{\"action\":\"click\",\"target\":\"e1\",\"button\":\"primary\"}")]
    [InlineData("{\"action\":\"fill\",\"target\":\"e1\"}")]
    [InlineData("{\"action\":\"press\"}")]
    [InlineData("{\"action\":\"drag\",\"target\":\"e1\"}")]
    [InlineData("{\"action\":\"drop\",\"target\":\"e1\"}")]
    [InlineData("{\"action\":\"drop\",\"target\":\"e1\",\"content_type\":\"text/plain\"}")]
    [InlineData("{\"action\":\"upload\",\"paths\":[\"../secret\"]}")]
    [InlineData("{\"action\":\"upload\",\"paths\":[]}")]
    [InlineData("{\"action\":\"upload\",\"paths\":[\"/tmp/secret\"]}")]
    [InlineData("{\"action\":\"resize\",\"width\":800}")]
    [InlineData("{\"action\":\"resize\",\"width\":8193,\"height\":600}")]
    [InlineData("{\"action\":\"tab_select\",\"index\":-1}")]
    [InlineData("{\"action\":\"request\",\"index\":0}")]
    [InlineData("{\"action\":\"route\"}")]
    [InlineData("{\"action\":\"route\",\"pattern\":\"**/*\",\"status_code\":99}")]
    [InlineData("{\"action\":\"network\",\"state\":\"slow\"}")]
    [InlineData("{\"action\":\"run_code\",\"code\":\"\"}")]
    [InlineData("{\"action\":\"video_start\",\"width\":800}")]
    [InlineData("{\"action\":\"video_start\",\"path\":\"demo.mp4\"}")]
    [InlineData("{\"action\":\"state_save\"}")]
    [InlineData("{\"action\":\"state_load\",\"path\":\"auth.txt\"}")]
    [InlineData("{\"action\":\"pdf\",\"path\":\"page.png\"}")]
    [InlineData("{\"action\":\"snapshot\",\"path\":\"page.json\"}")]
    [InlineData("{\"action\":\"status\",\"url\":\"https://example.com\"}")]
    [InlineData("{\"action\":\"status\",\"mobile\":true}")]
    [InlineData("{\"action\":\"goto\",\"url\":\"https://example.com\",\"device\":\"iPhone 15\"}")]
    [InlineData("{\"action\":\"open\",\"url\":\"file:///etc/passwd\"}")]
    [InlineData("{\"action\":\"open\",\"url\":\"https:/missing-host\"}")]
    [InlineData("{\"action\":\"open\",\"url\":\"https://user:pass@example.com\"}")]
    [InlineData("{\"action\":\"open\",\"device\":\"iPhone 15\",\"mobile\":true}")]
    [InlineData("{\"action\":\"screenshot\",\"path\":\"../page.png\"}")]
    [InlineData("{\"action\":\"screenshot\",\"path\":\"page.svg\"}")]
    [InlineData("{\"action\":\"open\",\"session\":\"../shared\"}")]
    [InlineData("{\"action\":\"open\",\"extra\":true}")]
    [InlineData("{\"action\":\"open\",\"action\":\"close\"}")]
    public void MalformedUnsafeAndContradictoryArgumentsFailClosed(string json)
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(
            json, out var arguments, out var error));

        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void IrrelevantFieldErrorListsAcceptedFieldsForTheAction()
    {
        foreach (var json in new[]
                 {
                     "{\"action\":\"requests\",\"limit\":10}",
                     "{\"limit\":10,\"action\":\"requests\"}"
                 })
        {
            Assert.False(PlaywrightPageTool.TryParseArguments(
                json, out var arguments, out var error));

            Assert.Null(arguments);
            Assert.Equal(
                "playwright_page action 'requests' does not accept 'limit'. " +
                "Accepted fields: action, clear, filter, include_static, session. " +
                "Example: {\"action\":\"requests\",\"filter\":\"/api/\"}.",
                error);
        }
    }

    [Fact]
    public void CliArgumentsAreConversationScopedAndKeepUntrustedValuesPositional()
    {
        var conversationId = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var arguments = Parse("""
            {"action":"fill","target":"--target","text":"--submit","submit":true,"session":"form"}
            """);

        var cli = PlaywrightPageTool.CliArguments(
            arguments, conversationId, "/workspace").ToArray();

        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555-form",
             "fill", "--submit", "--", "--target", "--submit"],
            cli);
        Assert.Throws<ArgumentException>(() =>
            PlaywrightPageTool.CliArguments(arguments, Guid.Empty, "/workspace"));
    }

    [Fact]
    public void ScreenshotAndSnapshotMapOnlyToSupportedCliFlags()
    {
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "snapshot",
             "--depth=3", "--", "e2"],
            PlaywrightPageTool.CliArguments(
                Parse("{\"action\":\"snapshot\",\"target\":\"e2\",\"depth\":3}"),
                Guid.Parse("11111111-2222-4333-8444-555555555555"), "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "screenshot",
             "--filename=shots/full.webp", "--full-page"],
            PlaywrightPageTool.CliArguments(
                Parse("{\"action\":\"screenshot\",\"path\":\"shots/full.webp\",\"full_page\":true}"),
                Guid.Parse("11111111-2222-4333-8444-555555555555"), "/workspace"));
    }

    [Theory]
    [InlineData("{\"action\":\"back\"}", "go-back")]
    [InlineData("{\"action\":\"forward\"}", "go-forward")]
    [InlineData("{\"action\":\"double_click\",\"target\":\"e1\"}", "dblclick")]
    [InlineData("{\"action\":\"dialog_accept\"}", "dialog-accept")]
    [InlineData("{\"action\":\"tab_new\"}", "tab-new")]
    [InlineData("{\"action\":\"tab_select\",\"index\":0}", "tab-select")]
    [InlineData("{\"action\":\"tab_close\"}", "tab-close")]
    [InlineData("{\"action\":\"state_save\",\"path\":\"auth.json\"}", "state-save")]
    [InlineData("{\"action\":\"routes\"}", "route-list")]
    [InlineData("{\"action\":\"network\",\"state\":\"online\"}", "network-state-set")]
    [InlineData("{\"action\":\"evaluate\",\"code\":\"() => 1\"}", "eval")]
    [InlineData("{\"action\":\"run_code\",\"code\":\"async page => page.url()\"}", "run-code")]
    [InlineData("{\"action\":\"trace_start\"}", "tracing-start")]
    [InlineData("{\"action\":\"trace_stop\"}", "tracing-stop")]
    [InlineData("{\"action\":\"video_start\"}", "video-start")]
    [InlineData("{\"action\":\"video_stop\"}", "video-stop")]
    public void NativeActionNamesMapToExactPinnedCliCommands(string json, string command)
    {
        var cli = PlaywrightPageTool.CliArguments(
            Parse(json), Guid.Parse("11111111-2222-4333-8444-555555555555"),
            "/workspace");

        Assert.Equal(command, cli[2]);
    }

    [Fact]
    public void AdvancedFlagsAndValuesMapWithoutShellInterpolation()
    {
        var conversation = Guid.Parse("11111111-2222-4333-8444-555555555555");

        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "dblclick",
             "--modifiers=ControlOrMeta", "--modifiers=Shift", "--", "--target", "right"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"double_click","target":"--target","button":"right","modifiers":["ControlOrMeta","Shift"]}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "find",
             "--regex=--flag-looking-pattern"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"find","pattern":"--flag-looking-pattern"}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "route",
             "--status=418", "--body=--not-an-option", "--content-type=application/json",
             "--", "**/api"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"route","pattern":"**/api","status_code":418,"text":"--not-an-option","content_type":"application/json"}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "upload", "--",
             "/workspace/fixtures/a.txt", "/workspace/fixtures/b.txt"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"upload","paths":["fixtures/a.txt","fixtures/b.txt"]}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "drop",
             "--path=/workspace/fixtures/a.txt", "--data=text/plain=--data", "--", "e3"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"drop","target":"e3","paths":["fixtures/a.txt"],"text":"--data"}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "open",
             "--device=iPhone 15", "--", "about:blank"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"open","url":"about:blank","device":"iPhone 15"}
                """), conversation, "/workspace"));
    }

    [Fact]
    public void ArtifactAndInspectionOptionsMapToExactPinnedCliFlags()
    {
        var conversation = Guid.Parse("11111111-2222-4333-8444-555555555555");

        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "requests",
             "--static", "--filter=/api/.*", "--clear"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"requests","filter":"/api/.*","include_static":true,"clear":true}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "eval",
             "--filename=artifacts/title.json", "--", "() => document.title", "e2"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"evaluate","code":"() => document.title","target":"e2","path":"artifacts/title.json"}
                """), conversation, "/workspace"));
        Assert.Equal(
            ["--json", "-s=conversation-11111111222243338444555555555555", "video-start",
             "--size=800x600", "--", "artifacts/demo.webm"],
            PlaywrightPageTool.CliArguments(Parse("""
                {"action":"video_start","path":"artifacts/demo.webm","width":800,"height":600}
                """), conversation, "/workspace"));
    }

    [Fact]
    public void RuntimeValidationRejectsIdentityAndDenormalizedArguments()
    {
        var valid = Parse("{\"action\":\"find\",\"text\":\"needle\"}");
        ExecRuntimeHost.ValidatePlaywright(new PlaywrightRuntimeRequest(
            Guid.NewGuid(), Guid.NewGuid(), valid));

        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidatePlaywright(
            new PlaywrightRuntimeRequest(Guid.Empty, Guid.NewGuid(), valid)));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidatePlaywright(
            new PlaywrightRuntimeRequest(
                Guid.NewGuid(), Guid.NewGuid(), valid with { Url = "https://example.com" })));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidatePlaywright(
            new PlaywrightRuntimeRequest(Guid.NewGuid(), Guid.NewGuid(), valid with { DefaultIdleMinutes = 121 })));

        var upload = Parse("{\"action\":\"upload\",\"paths\":[\"a.txt\",\"b.txt\"]}");
        ExecRuntimeHost.ValidatePlaywright(new PlaywrightRuntimeRequest(
            Guid.NewGuid(), Guid.NewGuid(), upload));
        Assert.Throws<ArgumentException>(() => ExecRuntimeHost.ValidatePlaywright(
            new PlaywrightRuntimeRequest(
                Guid.NewGuid(), Guid.NewGuid(), upload with { Paths = ["../escape"] })));
    }

    [Fact]
    public void DaemonFallbackMatchesOnlyTheExactInternalSessionCommand()
    {
        const string session = "conversation-11111111222243338444555555555555";
        static byte[] Command(string rest) => Encoding.UTF8.GetBytes(
            "/usr/local/bin/node\0" +
            "/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js\0" + rest);

        Assert.True(PlaywrightPageRunner.TryParseSessionDaemonCommandLine(Command(session + "\0"), out var parsed));
        Assert.Equal(session, parsed);
        Assert.False(PlaywrightPageRunner.TryParseSessionDaemonCommandLine(Command(session + "\0x"), out _));
        // A manual open can set an idle time; the unmanaged sweep must still find that daemon.
        Assert.True(PlaywrightPageRunner.TryParseSessionDaemonCommandLine(
            Command(session + "\0--mobile\0--device=Pixel 10\0--idle-timeout=60000\0"), out _));
        Assert.False(PlaywrightPageRunner.TryParseSessionDaemonCommandLine(Command(session + "\0--unexpected\0"), out _));
        Assert.False(PlaywrightPageRunner.TryParseSessionDaemonCommandLine([0xff, 0], out _));
    }

    [Theory]
    [InlineData("run_code", "{\"result\":\"{\\\"ready\\\":true}\"}", JsonValueKind.Object)]
    [InlineData("run_code", "{\"result\":\"42\"}", JsonValueKind.Number)]
    [InlineData("evaluate", "{\"result\":\"\\\"page title\\\"\"}", JsonValueKind.String)]
    [InlineData("evaluate", "{\"result\":\"non-json text\"}", JsonValueKind.String)]
    [InlineData("status", "{\"result\":\"42\"}", JsonValueKind.String)]
    public void ScriptResultsDecodeOneJsonLayerOnly(
        string action,
        string json,
        JsonValueKind expectedKind)
    {
        using var document = JsonDocument.Parse(json);

        var result = PlaywrightPageRunner.CompactResult(document.RootElement, action);

        Assert.NotNull(result);
        Assert.Equal(expectedKind, result.Value.ValueKind);
    }

    [Fact]
    public async Task MissingWorkspaceInputsFailBeforePlaywrightStarts()
    {
        Directory.CreateDirectory(_workspaceRoot);
        var result = await PlaywrightPageRunner.ExecuteAsync(
            _workspaceRoot,
            Guid.NewGuid(),
            Parse("{\"action\":\"upload\",\"paths\":[\"missing.txt\"]}"),
            default, () => throw new InvalidOperationException("Owner factory must not run for missing input."));

        Assert.Equal("execution_failed", result.Status);
        Assert.Contains("safely open workspace path", result.Error,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{\"action\":\"open\",\"idle_minutes\":0}")]
    [InlineData("{\"action\":\"open\",\"idle_minutes\":121}")]
    [InlineData("{\"action\":\"open\",\"idle_minutes\":1.5}")]
    [InlineData("{\"action\":\"open\",\"idle_minutes\":\"30\"}")]
    [InlineData("{\"action\":\"open\",\"idle_minutes\":null}")]
    [InlineData("{\"action\":\"status\",\"idle_minutes\":30}")]
    public void RejectsInvalidOrInapplicableIdleLifetime(string json)
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(json, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void IdleLifetimeSurvivesRuntimeValidationWithoutLeakingIntoCliArguments()
    {
        var arguments = Parse("{\"action\":\"open\",\"idle_minutes\":120}");
        Assert.Equal(120, arguments.IdleMinutes);
        Assert.True(PlaywrightPageTool.Equivalent(arguments,
            Parse(JsonSerializer.Serialize(PlaywrightPageTool.ToValidationPayload(arguments)))));
        Assert.DoesNotContain(PlaywrightPageTool.CliArguments(arguments, Guid.NewGuid(), _workspaceRoot),
            argument => argument.Contains("idle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StateLoadReopensReapedSessionAndHonorsItsIdleLifetime()
    {
        var actions = new List<string>();
        var closed = new List<PlaywrightSessionClosed>();
        Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            actions.Add(arguments.Action);
            return Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments), null, null));
        }
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run, sessionClosed: closed.Add);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"open\",\"idle_minutes\":120}"), default);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(31), default);
        Assert.Equal(["open"], actions);
        Assert.Empty(closed);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(121), default);
        Assert.Equal(["open", "close"], actions);
        var idle = Assert.Single(closed);
        Assert.Equal(agent, idle.AgentId);
        Assert.Equal(conversation, idle.ConversationId);
        Assert.Equal("default", idle.Session);
        Assert.Equal("idle", idle.Reason);
        var restored = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"state_load\",\"path\":\"auth.json\"}"), default);
        Assert.Equal("succeeded", restored.Status);
        Assert.Equal("state_load", restored.Action);
        Assert.Equal(["open", "close", "open", "state_load"], actions);
        await manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"status\"}"), default);
        Assert.Equal("status", actions[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StateLoadOnExistingSessionDoesNotReopenOrLoseItsIdleSetting(bool loadSucceeds)
    {
        var actions = new List<string>();
        Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            actions.Add(arguments.Action);
            return Task.FromResult(new PlaywrightPageResult(
                arguments.Action == "state_load" && !loadSucceeds ? "failed" : "succeeded",
                arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null));
        }
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"open\",\"idle_minutes\":120}"), default);
        var result = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"state_load\",\"path\":\"auth.json\"}"), default);
        Assert.Equal(loadSucceeds ? "succeeded" : "failed", result.Status);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(31), default);
        Assert.Equal(["open", "state_load"], actions);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"status\"}"), default)).Status);
    }

    [Fact]
    public async Task ASubagentsDefaultIdleTimeAppliesToEverySessionItStartsAndNeverReplacesANamedOne()
    {
        static Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___) =>
            Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null));
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot), startSweeper: false, runner: Run);
        var conversation = Guid.NewGuid();
        async Task Act(string json)
        {
            var arguments = Parse(json) with { DefaultIdleMinutes = PlaywrightPageTool.SubagentIdleMinutes };
            var request = new PlaywrightRuntimeRequest(Guid.NewGuid(), conversation, arguments);
            ExecRuntimeHost.ValidatePlaywright(request);
            var received = JsonSerializer.Deserialize<PlaywrightRuntimeRequest>(JsonSerializer.Serialize(request, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
            await manager.ExecuteAsync(conversation, conversation, received.Arguments, default);
        }
        await Act("{\"action\":\"goto\",\"url\":\"https://example.com\",\"session\":\"default-time\"}");
        await Act("{\"action\":\"open\",\"idle_minutes\":60,\"session\":\"named-time\"}");
        await Act("{\"action\":\"state_load\",\"path\":\"auth.json\",\"session\":\"named-time\"}");
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(9), default);
        Assert.Equal(2, manager.LiveSessionCount);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(11), default);
        Assert.Equal(1, manager.LiveSessionCount);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(61), default);
        Assert.Equal(0, manager.LiveSessionCount);
    }

    [Fact]
    public async Task IdleClosureEventIsPublishedAfterSessionCanBeRestored()
    {
        static Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___) => Task.FromResult(new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null));
        PlaywrightSessionManager? manager = null;
        PlaywrightPageResult? restored = null;
        await using var owned = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run, sessionClosed: closed =>
            {
                if (closed.Reason == "idle")
                    restored = manager!.ExecuteAsync(closed.AgentId, closed.ConversationId,
                        Parse("{\"action\":\"state_load\",\"path\":\"state.json\"}"), default)
                        .GetAwaiter().GetResult();
            });
        manager = owned;
        await manager.ExecuteAsync(Guid.NewGuid(), Guid.NewGuid(), Parse("{\"action\":\"open\"}"), default);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(31), default);
        Assert.NotNull(restored);
        Assert.Equal("succeeded", restored.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutdownReportsOnlyConfirmedClosedSessions(bool closeSucceeds)
    {
        var closed = new List<PlaywrightSessionClosed>();
        Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___) => Task.FromResult(new PlaywrightPageResult(
                arguments.Action == "close" && !closeSucceeds ? "failed" : "succeeded",
                arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null));
        var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run, sessionClosed: closed.Add,
            terminateSession: (_, _) => Task.FromResult(false));
        await manager.ExecuteAsync(Guid.NewGuid(), Guid.NewGuid(),
            Parse("{\"action\":\"open\",\"session\":\"work\"}"), default);
        if (closeSucceeds)
        {
            await manager.DisposeAsync();
            Assert.Equal("runtime_shutdown", Assert.Single(closed).Reason);
            Assert.Equal("work", closed[0].Session);
        }
        else
        {
            await Assert.ThrowsAsync<AggregateException>(() => manager.DisposeAsync().AsTask());
            Assert.Empty(closed);
        }
    }

    [Fact]
    public async Task ShutdownCancelsAndJoinsActiveAndQueuedCallsBeforeDisposingSessionGates()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        async Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken)
        {
            lock (calls) calls.Add(arguments.Action);
            if (arguments.Action == "goto")
            {
                using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            return new("succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null);
        }
        var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default);
        var active = manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"goto\",\"url\":\"https://example.com\"}"), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"status\"}"), default);
        var disposal = manager.DisposeAsync().AsTask();
        var secondDisposal = manager.DisposeAsync().AsTask();
        Assert.Same(disposal, secondDisposal);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(disposal.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.SweepIdleAsync(DateTimeOffset.UtcNow, default));
        release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["open", "goto", "close"], calls);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task ShutdownRetainsUnconfirmedSessionForExplicitCleanupRetryWithoutReplayingCommands()
    {
        var allowCleanup = false;
        var closeCalls = 0;
        var closed = new List<PlaywrightSessionClosed>();
        Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            if (arguments.Action == "close") closeCalls++;
            return Task.FromResult(new PlaywrightPageResult(
                arguments.Action == "close" && !allowCleanup ? "failed" : "succeeded",
                arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null));
        }
        var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot), startSweeper: false,
            runner: Run, terminateSession: (_, _) => Task.FromResult(false), sessionClosed: closed.Add);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default);
        await Assert.ThrowsAsync<AggregateException>(() => manager.DisposeAsync().AsTask());
        Assert.Equal(1, closeCalls);
        Assert.Empty(closed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default));
        allowCleanup = true;
        await manager.DisposeAsync();
        Assert.Equal(2, closeCalls);
        Assert.Equal("runtime_shutdown", Assert.Single(closed).Reason);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("state_load")]
    public async Task FailedRestoreCleansNewSessionAndKeepsFailureVisible(string failedAction)
    {
        var actions = new List<string>();
        Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            actions.Add(arguments.Action);
            return Task.FromResult(new PlaywrightPageResult(
                arguments.Action == failedAction ? "failed" : "succeeded", arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments), null,
                arguments.Action == failedAction ? "restore fixture failed" : null));
        }
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var restored = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"state_load\",\"path\":\"auth.json\"}"), default);
        Assert.Equal("failed", restored.Status);
        Assert.Equal("state_load", restored.Action);
        Assert.Equal("restore fixture failed", restored.Error);
        Assert.Equal("close", actions[^1]);
        await AssertClosedAsync(manager, agent, conversation);
    }

    [Fact]
    public async Task SessionManagerEnforcesCapsAndReleasesClosedCapacity()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        static Task<PlaywrightPageResult> Succeed(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___) =>
            Task.FromResult(new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null));
        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Succeed);
        var globalAgent = Guid.NewGuid();
        var conversations = Enumerable.Range(0, PlaywrightSessionManager.MaximumSessions / 2)
            .Select(_ => Guid.NewGuid()).ToArray();
        foreach (var conversation in conversations)
        {
            Assert.Equal("succeeded", (await manager.ExecuteAsync(
                globalAgent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
            Assert.Equal("succeeded", (await manager.ExecuteAsync(
                globalAgent, conversation,
                Parse("{\"action\":\"open\",\"session\":\"second\"}"), default)).Status);
        }

        var limited = await manager.ExecuteAsync(
            globalAgent, Guid.NewGuid(), Parse("{\"action\":\"open\"}"), default);
        Assert.Equal("resource_limit", limited.Status);
        Assert.Contains("None is this conversation's", limited.Error, StringComparison.Ordinal);

        var firstAgent = Guid.NewGuid();
        var firstConversation = Guid.NewGuid();
        await using var perConversation = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Succeed);
        Assert.Equal("succeeded", (await perConversation.ExecuteAsync(
            firstAgent, firstConversation, Parse("{\"action\":\"open\"}"), default)).Status);
        Assert.Equal("succeeded", (await perConversation.ExecuteAsync(
            firstAgent, firstConversation,
            Parse("{\"action\":\"open\",\"session\":\"two\"}"), default)).Status);
        Assert.Equal("resource_limit", (await perConversation.ExecuteAsync(
            firstAgent, firstConversation,
            Parse("{\"action\":\"open\",\"session\":\"three\"}"), default)).Status);
        Assert.Equal("succeeded", (await perConversation.ExecuteAsync(
            firstAgent, firstConversation,
            Parse("{\"action\":\"close\",\"session\":\"two\"}"), default)).Status);
        Assert.Equal("succeeded", (await perConversation.ExecuteAsync(
            firstAgent, firstConversation,
            Parse("{\"action\":\"open\",\"session\":\"three\"}"), default)).Status);
    }

    [Fact]
    public async Task ScopedBrowserCleanupFencesOldAdmissionsAndPreservesOtherConversations()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var calls = new List<(Guid Conversation, string Action)>();
        Task<PlaywrightPageResult> Run(string _, Guid conversation, PlaywrightPageTool.Arguments arguments, CancellationToken __)
        {
            calls.Add((conversation, arguments.Action));
            return Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments), null, null));
        }
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run, executionScopes: scopes);
        var agent = Guid.NewGuid();
        var selected = Guid.NewGuid();
        var other = Guid.NewGuid();
        var run = Guid.NewGuid();
        var fence = scopes.State().Fence;
        await manager.ExecuteAsync(agent, selected, Parse("{\"action\":\"open\"}"), default, fence, run);
        await manager.ExecuteAsync(agent, other, Parse("{\"action\":\"open\"}"), default, fence, run);
        var stale = manager.CaptureAdmission(agent, selected, fence, run);
        var captured = manager.GetOwnership(fence);
        var closed = await manager.CloseManagedScopeAsync(agent, selected, fence,
            captured.Owners.Where(item => item.ConversationId == selected).ToArray(), default);
        Assert.True(closed.ControlAdmitted);
        Assert.True(closed.SettlementConfirmed);
        Assert.True(closed.ResourcesRetired);
        Assert.Equal(1, closed.OwnersObserved);
        Assert.Null(closed.Error);
        Assert.Single(calls, item => item.Conversation == selected && item.Action == "close");
        Assert.DoesNotContain(calls, item => item.Conversation == other && item.Action == "close");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ExecuteAsync(agent, selected,
            Parse("{\"action\":\"open\"}"), default, fence, run, admission: stale));
        manager.AdvanceAdmissionGeneration(fence); // An idempotent generation read cannot revive old admissions.
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ExecuteAsync(agent, selected,
            Parse("{\"action\":\"open\"}"), default, fence, run, admission: stale));
        Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, other,
            Parse("{\"action\":\"reload\"}"), default, fence, run)).Status);
        Assert.DoesNotContain(manager.GetOwnership(fence).Owners, item => item.ConversationId == selected);
        await Assert.ThrowsAsync<ArgumentException>(() => manager.CloseManagedScopeAsync(
            agent, Guid.NewGuid(), fence, [], default));
    }

    [Fact]
    public async Task ScopeCleanupJoinsARegisteredOperationAndBlocksRacingAdmissions()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PlaywrightPageResult> Run(string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken token)
        {
            if (arguments.Action == "open") { entered.TrySetResult(); await release.Task.WaitAsync(token); }
            return new("succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null);
        }
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run, executionScopes: scopes);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        var fence = scopes.State().Fence;
        var opening = manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default, fence, run);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var captured = manager.GetOwnership(fence);
        var reserved = Assert.Single(captured.Owners);
        Assert.True(reserved.HasActiveOperations);
        Assert.False(reserved.HasNativeOwner);
        Assert.False(reserved.SettlementConfirmed);
        var closing = manager.CloseManagedScopeAsync(agent, conversation, fence, captured.Owners, default);
        try
        {
            Assert.False(closing.IsCompleted);
            Assert.True(Assert.Single(manager.GetOwnership(fence).Owners).CleanupInProgress);
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ExecuteAsync(agent, conversation,
                Parse("{\"action\":\"open\",\"session\":\"racing\"}"), default, fence, run));
        }
        finally { release.TrySetResult(); }
        await opening;
        var result = await closing;
        Assert.True(result.SettlementConfirmed);
        Assert.True(result.ResourcesRetired);
        Assert.True(result.ControlAdmitted);
        Assert.Equal(1, result.OwnersObserved);
        var status = await manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"status\"}"), default, fence, run);
        Assert.False(status.Result!.Value.GetProperty("open").GetBoolean());
    }

    [Fact]
    public async Task OwnershipSnapshotRejectsNewTargetActivityAndSlotReplacementWithoutBlockingOtherConversations()
    {
        await using var scopes = new TrackedFileExecutionRegistry(Guid.NewGuid());
        var closes = new List<Guid>();
        Task<PlaywrightPageResult> Run(string _, Guid conversation, PlaywrightPageTool.Arguments arguments, CancellationToken __)
        {
            if (arguments.Action == "close") closes.Add(conversation);
            return Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments), null, null));
        }
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot),
            startSweeper: false, runner: Run, executionScopes: scopes);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var other = Guid.NewGuid();
        var run = Guid.NewGuid();
        var fence = scopes.State().Fence;
        await manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default, fence, run);
        var original = manager.GetOwnership(fence);
        // Capture invalidates a pending old close even before the new alias or
        // action has acquired a resident slot or sent a CLI request.
        var admitted = manager.CaptureAdmission(agent, conversation, fence, run);
        var rejected = await manager.CloseManagedScopeAsync(agent, conversation, fence, original.Owners, default);
        Assert.False(rejected.ControlAdmitted);
        Assert.False(rejected.SettlementConfirmed);
        Assert.Empty(closes);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"reload\"}"), default, fence, run, admission: admitted)).Status);
        var fresh = manager.GetOwnership(fence);
        await manager.ExecuteAsync(agent, other, Parse("{\"action\":\"open\"}"), default, fence, run);
        var closed = await manager.CloseManagedScopeAsync(agent, conversation, fence, fresh.Owners, default);
        Assert.True(closed.ControlAdmitted);
        Assert.True(closed.ResourcesRetired);
        Assert.Equal([conversation], closes);
        await manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default, fence, run);
        var replacement = manager.GetOwnership(fence).Owners.Single(item => item.ConversationId == conversation);
        Assert.NotEqual(Assert.Single(original.Owners).SlotId, replacement.SlotId);
        var obsolete = await manager.CloseManagedScopeAsync(agent, conversation, fence, fresh.Owners, default);
        Assert.False(obsolete.ControlAdmitted);
        Assert.Single(closes);
        Assert.Contains(manager.GetOwnership(fence).Owners, item => item.ConversationId == other);
    }

    [Fact]
    public async Task ClosingAnUntrackedSessionSerializesWithItsQueuedOpen()
    {
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        var openCalls = 0;
        async Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken token)
        {
            if (arguments.Action == "close" && !closeStarted.Task.IsCompleted)
            {
                closeStarted.TrySetResult();
                await releaseClose.Task.WaitAsync(token);
                opened = false;
            }
            else if (arguments.Action == "open")
            {
                openCalls++;
                opened = true;
            }
            return new("succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null);
        }

        await using var manager = new PlaywrightSessionManager(
            new OwnerWorkspace(_workspaceRoot), startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var closing = manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"close\"}"), default);
        await closeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var opening = manager.ExecuteAsync(agent, conversation, Parse("{\"action\":\"open\"}"), default);
        try
        {
            Assert.Equal(0, openCalls);
            Assert.False(opening.IsCompleted);
        }
        finally
        {
            releaseClose.TrySetResult();
        }
        Assert.Equal("succeeded", (await closing).Status);
        Assert.Equal("succeeded", (await opening).Status);
        Assert.Equal(1, openCalls);
        Assert.True(opened);
    }

    [Fact]
    public async Task FailedUntrackedCloseRetainsCapacityUntilCleanupIsConfirmed()
    {
        var untrackedConversation = Guid.NewGuid();
        var allowCleanup = false;
        Task<PlaywrightPageResult> Run(
            string _, Guid conversation, PlaywrightPageTool.Arguments arguments, CancellationToken __)
        {
            var failed = conversation == untrackedConversation && arguments.Action == "close" && !allowCleanup;
            return Task.FromResult(new PlaywrightPageResult(
                failed ? "failed" : "succeeded", arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments), null, failed ? "cleanup unavailable" : null));
        }

        await using var manager = new PlaywrightSessionManager(
            new OwnerWorkspace(_workspaceRoot), startSweeper: false, runner: Run,
            terminateSession: (_, _) => Task.FromResult(false));
        var agent = Guid.NewGuid();
        try
        {
            Assert.Equal("failed", (await manager.ExecuteAsync(agent, untrackedConversation,
                Parse("{\"action\":\"close\"}"), default)).Status);
            for (var index = 1; index < PlaywrightSessionManager.MaximumSessions; index++)
                Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, Guid.NewGuid(),
                    Parse("{\"action\":\"open\"}"), default)).Status);

            Assert.Equal("resource_limit", (await manager.ExecuteAsync(agent, Guid.NewGuid(),
                Parse("{\"action\":\"open\"}"), default)).Status);
            // Unknown close operations also reserve bounded ownership before native I/O.
            Assert.Equal("resource_limit", (await manager.ExecuteAsync(agent, Guid.NewGuid(),
                Parse("{\"action\":\"close\"}"), default)).Status);

            allowCleanup = true;
            Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, untrackedConversation,
                Parse("{\"action\":\"close\"}"), default)).Status);
            Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, Guid.NewGuid(),
                Parse("{\"action\":\"open\"}"), default)).Status);
        }
        finally
        {
            allowCleanup = true;
        }
    }

    [Fact]
    public async Task SessionManagerSerializesOperationsAndClosesIdleSessions()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var active = 0;
        var maximumActive = 0;
        var actions = new List<string>();
        async Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken)
        {
            lock (actions) actions.Add(arguments.Action);
            var current = Interlocked.Increment(ref active);
            maximumActive = Math.Max(maximumActive, current);
            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref active);
            return new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null);
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        var first = manager.ExecuteAsync(
            agent, conversation,
            Parse("{\"action\":\"goto\",\"url\":\"https://example.com/a\"}"), default);
        var second = manager.ExecuteAsync(
            agent, conversation,
            Parse("{\"action\":\"goto\",\"url\":\"https://example.com/b\"}"), default);
        await Task.WhenAll(first, second);

        Assert.Equal(1, maximumActive);
        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromMinutes(1),
            default);
        Assert.Equal("close", actions[^1]);
        await AssertClosedAsync(manager, agent, conversation);
    }

    [Fact]
    public async Task SessionManagerReapsExpiredAndExcessUnmanagedCliSessions()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        static Task<PlaywrightPageResult> Succeed(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___) =>
            Task.FromResult(new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var workspace = workspaces.EnsureAgentWorkspace(agent);
        var now = DateTimeOffset.UtcNow;
        var managedSession = new PlaywrightDaemonSession(
            1,
            workspace,
            PlaywrightPageTool.RuntimeSession(
                new PlaywrightPageTool.Arguments("open"), conversation),
            now - TimeSpan.FromHours(23));
        var staleDuplicate = managedSession with
        {
            ProcessId = 11,
            StartedAt = now - PlaywrightSessionManager.UnmanagedSessionLifetime
                            - TimeSpan.FromMinutes(2)
        };
        var unmanaged = Enumerable.Range(0, PlaywrightSessionManager.MaximumSessions + 1)
            .Select(index => new PlaywrightDaemonSession(
                index + 2,
                workspace,
                $"diagnostic-{index}",
                now - (index == 0
                    ? PlaywrightSessionManager.UnmanagedSessionLifetime
                      + TimeSpan.FromMinutes(1)
                    : TimeSpan.FromHours(index))))
            .ToArray();
        var daemons = new[] { managedSession, staleDuplicate }.Concat(unmanaged).ToArray();
        var terminated = new List<PlaywrightDaemonSession>();
        await using var manager = new PlaywrightSessionManager(
            workspaces,
            startSweeper: false,
            runner: Succeed,
            listDaemonSessions: () => daemons,
            terminateDaemon: daemon =>
            {
                terminated.Add(daemon);
                return Task.FromResult(true);
            });
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);

        await manager.SweepIdleAsync(now, default);

        Assert.Equal(3, terminated.Count);
        Assert.Contains(staleDuplicate, terminated);
        Assert.Contains(unmanaged[0], terminated);
        Assert.Contains(unmanaged[^1], terminated);
        Assert.DoesNotContain(managedSession, terminated);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);
    }

    [Fact]
    public async Task QueuedOpenCanRecoverFromFailedInitialOpenAndRemainsTracked()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var openCalls = 0;
        async Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken)
        {
            if (arguments.Action == "open" && Interlocked.Increment(ref openCalls) == 1)
            {
                firstEntered.SetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
                return new PlaywrightPageResult(
                    "failed", "open", PlaywrightPageTool.SessionLabel(arguments),
                    null, "first open failed");
            }
            return new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null);
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var first = manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default);
        await firstEntered.Task;
        var retry = manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default);
        releaseFirst.SetResult();

        Assert.Equal("failed", (await first).Status);
        Assert.Equal("succeeded", (await retry).Status);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);
    }

    [Fact]
    public async Task FailedReopenClosesUnknownDaemonStateAndReleasesSession()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var openCalls = 0;
        var closeCalls = 0;
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            if (arguments.Action == "close") closeCalls++;
            var failed = arguments.Action == "open" && ++openCalls == 2;
            return Task.FromResult(new PlaywrightPageResult(
                failed ? "failed" : "succeeded",
                arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments),
                null,
                failed ? "reopen failed" : null));
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);

        Assert.Equal("failed", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        Assert.Equal(1, closeCalls);
        await AssertClosedAsync(manager, agent, conversation);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
    }

    [Fact]
    public async Task CancelledStartedOpenClosesUnknownDaemonStateAndReleasesCapacity()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCalls = 0;
        async Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken)
        {
            if (arguments.Action == "close")
            {
                closeCalls++;
                return new PlaywrightPageResult(
                    "succeeded", "close", PlaywrightPageTool.SessionLabel(arguments),
                    null, null);
            }
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        var opening = manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), cancellation.Token);
        await entered.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(1, closeCalls);
        await AssertClosedAsync(manager, agent, conversation);
    }

    [Fact]
    public async Task CancelledStartedActionPreservesItsOpenSession()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCalls = 0;
        async Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken)
        {
            if (arguments.Action == "goto")
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (arguments.Action == "close") closeCalls++;
            return new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null);
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        using var cancellation = new CancellationTokenSource();
        var navigation = manager.ExecuteAsync(
            agent, conversation,
            Parse("{\"action\":\"goto\",\"url\":\"https://example.com\"}"),
            cancellation.Token);
        await entered.Task;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navigation);
        Assert.Equal(0, closeCalls);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);
    }

    [Fact]
    public async Task FailedOpenCleanupRemainsAccountedUntilIdleRetrySucceeds()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var closeCalls = 0;
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            var failed = arguments.Action == "open"
                         || arguments.Action == "close" && ++closeCalls == 1;
            return Task.FromResult(new PlaywrightPageResult(
                failed ? "failed" : "succeeded",
                arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments),
                null,
                failed ? "operation failed" : null));
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run,
            terminateSession: (_, _) => Task.FromResult(false));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        Assert.Equal("failed", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);
        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromMinutes(1),
            default);
        Assert.Equal(2, closeCalls);
        await AssertClosedAsync(manager, agent, conversation);
    }

    [Fact]
    public async Task OversizedOpenResultKeepsSessionAvailableForBoundedFollowup()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var closeCalls = 0;
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            if (arguments.Action == "close") closeCalls++;
            return Task.FromResult(new PlaywrightPageResult(
                arguments.Action == "open" ? "output_limit_exceeded" : "succeeded",
                arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments),
                null,
                arguments.Action == "open" ? "snapshot was too large" : null));
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        Assert.Equal("output_limit_exceeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        Assert.Equal(0, closeCalls);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"find\",\"text\":\"needle\"}"),
            default)).Status);
    }

    [Fact]
    public async Task TimedOutActionPreservesSessionUntilIdleCleanup()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var closeCalls = 0;
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            if (arguments.Action == "close") closeCalls++;
            return Task.FromResult(new PlaywrightPageResult(
                arguments.Action == "goto" ? "timed_out" : "succeeded",
                arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments),
                null,
                arguments.Action == "goto" ? "navigation timed out" : null));
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);

        var timedOut = await manager.ExecuteAsync(
            agent, conversation,
            Parse("{\"action\":\"goto\",\"url\":\"https://example.com\"}"),
            default);
        Assert.Equal("timed_out", timedOut.Status);
        Assert.Contains("session remains open", timedOut.Error,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dialog_dismiss", timedOut.Error, StringComparison.Ordinal);
        Assert.Equal(0, closeCalls);
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);

        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout
                                  + TimeSpan.FromMinutes(1),
            default);

        Assert.Equal(1, closeCalls);
        await AssertClosedAsync(manager, agent, conversation);
        var expired = await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"reload\"}"), default);
        Assert.Contains("idle-expired", expired.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FailedCloseUsesOnlyTheMatchingDaemonFallback()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var closeCalls = 0;
        string? terminated = null;
        var agent = Guid.NewGuid();
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments,
            CancellationToken ___)
        {
            if (arguments.Action == "close") closeCalls++;
            return Task.FromResult(new PlaywrightPageResult(
                arguments.Action == "close" ? "failed" : "succeeded",
                arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments),
                null,
                arguments.Action == "close" ? "daemon did not respond" : null));
        }
        Task<bool> Terminate(string workspace, string session)
        {
            Assert.Equal(workspaces.EnsureAgentWorkspace(agent), workspace);
            terminated = session;
            return Task.FromResult(true);
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run,
            terminateSession: Terminate);
        var conversation = Guid.Parse("11111111-2222-4333-8444-555555555555");
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\",\"session\":\"work\"}"),
            default)).Status);

        Assert.Equal("failed", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"close\",\"session\":\"work\"}"),
            default)).Status);
        Assert.Equal(2, closeCalls);
        Assert.Equal(
            "conversation-11111111222243338444555555555555-work", terminated);
        var closed = await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\",\"session\":\"work\"}"), default);
        Assert.Equal("succeeded", closed.Status);
        Assert.False(closed.Result!.Value.GetProperty("open").GetBoolean());
    }

    [Fact]
    public async Task CancelledInitialOpensDoNotConsumeSessionCapacity()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        static Task<PlaywrightPageResult> Succeed(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___) =>
            Task.FromResult(new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null));
        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Succeed);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var agent = Guid.NewGuid();
        for (var index = 0; index < PlaywrightSessionManager.MaximumSessions; index++)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ExecuteAsync(
                agent, Guid.NewGuid(), Parse("{\"action\":\"open\"}"), cancelled.Token));
        }

        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, Guid.NewGuid(), Parse("{\"action\":\"open\"}"), default)).Status);
    }

    // Results label the unnamed session "default", so a model names it that way later.
    [Fact]
    public void TheNameDefaultMeansTheUnnamedSession()
    {
        Assert.Null(Parse("""{"action":"snapshot","session":"default"}""").Session);
        Assert.Equal("default", PlaywrightPageTool.SessionLabel(Parse("""{"action":"snapshot"}""")));
        Assert.Equal("defaults", Parse("""{"action":"snapshot","session":"defaults"}""").Session);
    }

    [Fact]
    public async Task BrowsersBeyondTheFourthNeedFreeMemory()
    {
        static Task<PlaywrightPageResult> Succeed(string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___) =>
            Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null, null));
        long? available = PlaywrightSessionManager.FreeMemoryForAnotherSession - 1;
        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot), startSweeper: false, runner: Succeed,
            availableMemory: () => available);
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        async Task<PlaywrightPageResult> Open(Guid owner, string session) =>
            await manager.ExecuteAsync(agent, owner, Parse($$"""{"action":"open","session":"{{session}}"}"""), default);
        Assert.Equal("succeeded", (await Open(conversation, "mine")).Status);
        for (var index = 1; index < PlaywrightSessionManager.SessionsWithoutMemoryCheck; index++)
            Assert.Equal("succeeded", (await Open(Guid.NewGuid(), "other")).Status);

        var refused = await Open(conversation, "second");
        Assert.Equal("resource_limit", refused.Status);
        Assert.Contains("Close this conversation's session first: mine.", refused.Error, StringComparison.Ordinal);
        // Closing starts no browser: it is answered also for a session that is not open.
        Assert.Equal("succeeded", (await manager.ExecuteAsync(agent, Guid.NewGuid(), Parse("""{"action":"close"}"""), default)).Status);
        available = PlaywrightSessionManager.FreeMemoryForAnotherSession;
        Assert.Equal("succeeded", (await Open(conversation, "second")).Status);
        Assert.Contains("mine, second", (await Open(conversation, "third")).Error, StringComparison.Ordinal);
        available = null; // No limit is known: only the count bounds.
        while (manager.LiveSessionCount < PlaywrightSessionManager.MaximumSessions)
            Assert.Equal("succeeded", (await Open(Guid.NewGuid(), "other")).Status);
        Assert.Equal("resource_limit", (await Open(Guid.NewGuid(), "other")).Status);
    }

    [Theory]
    [InlineData(0L, PlaywrightSessionManager.SessionsWithoutMemoryCheck)]
    [InlineData(PlaywrightSessionManager.FreeMemoryForAnotherSession, PlaywrightSessionManager.MaximumSessions)]
    public async Task DirectBrowsersKeepOnlyTheRoomThatTheMemoryLeaves(long available, int room)
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var now = DateTimeOffset.UtcNow;
        var daemons = Enumerable.Range(0, PlaywrightSessionManager.MaximumSessions)
            .Select(index => new PlaywrightDaemonSession(index + 1, workspaces.EnsureAgentWorkspace(Guid.NewGuid()), $"direct-{index}",
                now - TimeSpan.FromMinutes(index))).ToArray();
        var terminated = new List<PlaywrightDaemonSession>();
        await using var manager = new PlaywrightSessionManager(workspaces, startSweeper: false,
            runner: (_, _, _, _) => throw new InvalidOperationException("No action runs."),
            listDaemonSessions: () => daemons,
            terminateDaemon: daemon =>
            {
                terminated.Add(daemon);
                return Task.FromResult(true);
            },
            availableMemory: () => available);

        await manager.SweepIdleAsync(now, default);

        Assert.Equal(daemons.Skip(room).Reverse(), terminated); // The oldest first.
    }

    [Fact]
    public async Task FailedIdleCloseStaysTrackedAndIsRetried()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var closeCalls = 0;
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___)
        {
            var failedClose = arguments.Action == "close"
                              && Interlocked.Increment(ref closeCalls) == 1;
            return Task.FromResult(new PlaywrightPageResult(
                failedClose ? "failed" : "succeeded",
                arguments.Action,
                PlaywrightPageTool.SessionLabel(arguments),
                null,
                failedClose ? "close failed" : null));
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run,
            terminateSession: (_, _) => Task.FromResult(false));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromMinutes(1),
            default);

        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);
        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromMinutes(2),
            default);
        Assert.Equal(2, closeCalls);
        await AssertClosedAsync(manager, agent, conversation);
    }

    [Fact]
    public async Task IdleCloseOperationalExceptionStaysTrackedAndIsRetried()
    {
        var workspaces = new OwnerWorkspace(_workspaceRoot);
        var closeCalls = 0;
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___)
        {
            if (arguments.Action == "close"
                && Interlocked.Increment(ref closeCalls) == 1)
                throw new IOException("transient close failure");
            return Task.FromResult(new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                null, null));
        }

        await using var manager = new PlaywrightSessionManager(
            workspaces, startSweeper: false, runner: Run,
            terminateSession: (_, _) => Task.FromResult(false));
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"open\"}"), default)).Status);
        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromMinutes(1),
            default);

        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default)).Status);
        await manager.SweepIdleAsync(
            DateTimeOffset.UtcNow + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromMinutes(2),
            default);
        Assert.Equal(2, closeCalls);
        await AssertClosedAsync(manager, agent, conversation);
    }

    // status is a query: a closed session answers open=false instead of failing, while a
    // page action still fails with the reopen instruction.
    private static async Task AssertClosedAsync(
        PlaywrightSessionManager manager, Guid agent, Guid conversation)
    {
        var status = await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"status\"}"), default);
        Assert.Equal("succeeded", status.Status);
        Assert.False(status.Result!.Value.GetProperty("open").GetBoolean());
        var reload = await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"reload\"}"), default);
        Assert.Equal("failed", reload.Status);
        Assert.Contains("{\"action\":\"open\",\"url\":", reload.Error, StringComparison.Ordinal);
    }

    private static PlaywrightPageTool.Arguments Parse(string json)
    {
        Assert.True(PlaywrightPageTool.TryParseArguments(
            json, out var arguments, out var error), error);
        return arguments!;
    }

    [Fact]
    public void NativeAliasesRequireExactAsciiAndPathListsRejectBeforeMaterialization()
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(
            "{\"action\":\"open\",\"session\":\"name\\n\"}", out _, out var error));
        Assert.Contains("contain only", error, StringComparison.Ordinal);
        foreach (var invalid in new[] { "\\u0000", "\\ud800", "\\udfff" })
            Assert.False(PlaywrightPageTool.TryParseArguments(
                "{\"action\":\"type\",\"text\":\"" + invalid + "\"}", out _, out _));
        var payload = JsonSerializer.Serialize(new { action = "upload", paths = Enumerable.Repeat("file.txt", 10_000) });
        Assert.False(PlaywrightPageTool.TryParseArguments(payload, out _, out error));
        Assert.Contains("1 to 8", error, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot)) Directory.Delete(_workspaceRoot, recursive: true);
    }

    [Fact]
    public void PolicyPathsReportReadAndWriteWorkspaceFiles()
    {
        static (string, PathAccess)[] Paths(string json)
        {
            Assert.True(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error), error);
            return PlaywrightPageTool.PolicyPaths(arguments!).Select(path => (path.Path, path.Access)).ToArray();
        }

        // Uploads and dropped files are read (their bytes reach the page/context).
        Assert.Equal([("a.txt", PathAccess.Read), ("b.txt", PathAccess.Read)],
            Paths("{\"action\":\"upload\",\"paths\":[\"a.txt\",\"b.txt\"]}"));
        Assert.Equal([("f.txt", PathAccess.Read)],
            Paths("{\"action\":\"drop\",\"target\":\"e1\",\"paths\":[\"f.txt\"],\"text\":\"x\"}"));
        // state_load reads a saved session; output actions write their file.
        Assert.Equal([("auth/state.json", PathAccess.Read)], Paths("{\"action\":\"state_load\",\"path\":\"auth/state.json\"}"));
        Assert.Equal([("out/p.png", PathAccess.Write)], Paths("{\"action\":\"screenshot\",\"path\":\"out/p.png\"}"));
        Assert.Equal([("auth/s.json", PathAccess.Write)], Paths("{\"action\":\"state_save\",\"path\":\"auth/s.json\"}"));
        // A plain action names no file.
        Assert.Empty(Paths("{\"action\":\"reload\"}"));
    }
}
