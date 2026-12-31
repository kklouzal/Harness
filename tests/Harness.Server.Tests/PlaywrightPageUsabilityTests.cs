using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Model-facing recovery contracts for playwright_page: production failure classes
// (2026-09/10 audit) must return the cause and the next valid call, and only
// unambiguous corrections are applied, always with a reported note.
public sealed class PlaywrightPageUsabilityTests : IDisposable
{
    private readonly string _workspaceRoot = Directory.CreateDirectory(Path.Combine(
        Path.GetTempPath(), "harness-playwright-usability", Guid.NewGuid().ToString("N"))).FullName;

    // Exact stdout of pinned @playwright/cli 0.1.27 `--json open -- http://127.0.0.1:8765/`
    // with nothing listening (exit code 1): the cause is nested under "result".
    private const string FailedOpenStdout =
        "{\n  \"session\": \"conversation-0123\",\n  \"pid\": 2290947,\n  \"result\": {\n    \"isError\": true,\n" +
        "    \"error\": \"net::ERR_CONNECTION_REFUSED at http://127.0.0.1:8765/\\nCall log:\\n\\u001b[2m  - navigating to " +
        "\\\"http://127.0.0.1:8765/\\\", waiting until \\\"domcontentloaded\\\"\\u001b[22m\\n\"\n  }\n}\n";

    [Fact]
    public void FailedOpenReturnsTheNestedNavigationCauseWithoutTerminalEscapes()
    {
        var result = PlaywrightPageRunner.Interpret(
            "open", "default", "conversation-0123", 1, FailedOpenStdout, "");

        Assert.Equal("failed", result.Status);
        Assert.StartsWith("net::ERR_CONNECTION_REFUSED at http://127.0.0.1:8765/", result.Error);
        Assert.DoesNotContain("exited with code", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Error!);
        Assert.Contains("navigating to", result.Error, StringComparison.Ordinal);

        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(result));
        Assert.Contains("exec_status", payload.GetProperty("guidance").GetString());
    }

    [Fact]
    public void RootCliErrorsKeepTheCauseAndDropInjectedWrapperFrames()
    {
        const string stdout =
            "{\"isError\":true,\"error\":\"TypeError: Cannot read properties of null (reading 'click')\\n" +
            "    at eval (eval at evaluate (:311:30), <anonymous>:1:39)\\n" +
            "    at UtilityScript.evaluate (<anonymous>:313:16)\\n" +
            "    at UtilityScript.<anonymous> (<anonymous>:1:44)\"}";
        var result = PlaywrightPageRunner.Interpret("evaluate", "default", "conversation-0123", 1, stdout, "");

        Assert.Equal(
            "TypeError: Cannot read properties of null (reading 'click')\n" +
            "    at eval (eval at evaluate (:311:30), <anonymous>:1:39)",
            result.Error);
        var generic = PlaywrightPageRunner.Interpret("open", "default", "conversation-0123", 1, "", "");
        Assert.Equal("Playwright exited with code 1.", generic.Error);
        var succeeded = PlaywrightPageRunner.Interpret(
            "goto", "default", "conversation-0123", 0, "{\"snapshot\":{\"file\":\"page.yml\"}}", "");
        Assert.Equal("succeeded", succeeded.Status);
        Assert.Null(succeeded.Error);
    }

    [Fact]
    public void TextCutInsideAnEmojiStillReachesTheModel()
    {
        // innerText.slice(0, n): the CLI prints the evaluated value as JSON inside its own JSON.
        var evaluated = JsonSerializer.Serialize(new { result = """{"cut":"Sale \ud83d","whole":"\ud83d\ude00","path":"C:\\ud83d"}""" });
        var page = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            PlaywrightPageRunner.Interpret("evaluate", "default", "conversation-0123", 0, evaluated, ""))).GetProperty("result");
        Assert.Equal("Sale \uFFFD", page.GetProperty("cut").GetString());
        Assert.Equal("\U0001F600", page.GetProperty("whole").GetString());
        Assert.Equal("""C:\ud83d""", page.GetProperty("path").GetString());

        var failed = PlaywrightPageRunner.Interpret("click", "default", "conversation-0123", 1, """{"isError":true,"error":"No \ude00\ud83d button"}""", "");
        Assert.Equal("No \uFFFD\uFFFD button", failed.Error);
        const string intact = """{"a":"\\\\","b":"\u00e9 \ud83d\ude00"}""";
        Assert.Equal(intact, JsonEscapes.RepairSurrogates(intact));
    }

    [Fact]
    public void ARefFromAnEarlierPageSaysThatRefsAreNewAndHowToGetThem()
    {
        // The pinned CLI's own wording for a ref it no longer knows.
        var result = PlaywrightPageRunner.Interpret("click", "default", "conversation-0123", 1,
            """{"isError":true,"error":"Ref e3 not found in the current page snapshot. Try capturing new snapshot."}""", "");
        var guidance = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(result)).GetProperty("guidance").GetString()!;
        Assert.Contains("reload", guidance, StringComparison.Ordinal);
        Assert.Contains("find or snapshot", guidance, StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordingOfSeveralTabsSaysWhichVideoIsWhich()
    {
        var several = PlaywrightPageRunner.Interpret("video_stop", "default", "conversation-0123", 0,
            """{"result":"- [Video](out/demo.webm)\n- [Video](out/demo-1.webm)"}""", "");
        Assert.Equal(PlaywrightPageRunner.VideoOrderNote, several.Note);
        Assert.Null(PlaywrightPageRunner.Interpret("video_stop", "default", "conversation-0123", 0,
            """{"result":"- [Video](out/demo.webm)"}""", "").Note);
    }

    [Fact]
    public async Task ExpiredFilesTheCliNamedAreRemovedOnlyWhileTheAgentHasNoBrowser()
    {
        var now = DateTimeOffset.UtcNow;
        var checkedAt = now + PlaywrightSessionManager.IdleTimeout + TimeSpan.FromHours(1);
        static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH-mm-ss-fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var old = Time(checkedAt - PlaywrightOutputRetention.Retention);
        var recent = Time(checkedAt - PlaywrightOutputRetention.Retention + TimeSpan.FromMinutes(1));
        var trace = $"traces/trace-{(checkedAt - PlaywrightOutputRetention.Retention).ToUnixTimeMilliseconds()}";
        var agent = Guid.NewGuid();
        var outside = Path.Combine(_workspaceRoot, "outside");
        string[] expired = [$"page-{old}.yml", $"page-{old}.png", $"element-{old}.jpeg", $"console-{old}.log", $"video-{old}.webm",
            $"video-{old}-1.webm", $"{trace}.trace", $"{trace}-chunk1.trace", $"{trace}.network"];
        string[] kept = [$"page-{recent}.yml", $"storage-state-{old}.json", "login.png", "page-final.png", "invoice.pdf",
            $"notes/page-{old}.png", "page-2020-13-01T00-00-00-000Z.png", $"{trace}-findings.md"];
        string Output(string name) => Path.Combine(_workspaceRoot, agent.ToString("D"), ".playwright-cli", name);
        void Write(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        foreach (var name in expired.Concat(kept).Append("traces/resources/a.jpeg")) Write(Output(name));
        // A directory that a planted link stands for is never entered.
        Write(Path.Combine(outside, $"page-{old}.png"));
        var linked = Path.Combine(_workspaceRoot, Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(linked);
        Directory.CreateSymbolicLink(Path.Combine(linked, ".playwright-cli"), outside);

        await using var manager = new PlaywrightSessionManager(new OwnerWorkspace(_workspaceRoot), startSweeper: false,
            runner: (_, _, arguments, _) => Task.FromResult(new PlaywrightPageResult("succeeded", arguments.Action, "default", null, null)),
            listDaemonSessions: () => []);
        await manager.ExecuteAsync(agent, Guid.NewGuid(), Parse("""{"action":"open"}"""), default);
        await manager.SweepIdleAsync(DateTimeOffset.UtcNow, default);
        Assert.All(expired, name => Assert.True(File.Exists(Output(name)), name));

        // The idle sweep closes the browser first; the hourly check then finds none.
        await manager.SweepIdleAsync(checkedAt + TimeSpan.FromSeconds(30), default);
        Assert.All(expired, name => Assert.False(File.Exists(Output(name)), name));
        Assert.All(kept, name => Assert.True(File.Exists(Output(name)), name));
        Assert.True(File.Exists(Path.Combine(outside, $"page-{old}.png")));

        // What is still beside the shared trace resources, such as a trace kept under another name, may need them.
        Assert.True(File.Exists(Output("traces/resources/a.jpeg")));
        File.Delete(Output($"{trace}-findings.md"));
        await manager.SweepIdleAsync(checkedAt + TimeSpan.FromHours(2), default);
        Assert.False(Directory.Exists(Output("traces/resources")));
    }

    [Theory]
    [InlineData("{\"action\":\"goto\",\"url\":\"http://127.0.0.1:8944/game.html\"}", "goto")]
    [InlineData("{\"action\":\"tab_new\",\"url\":\"https://example.com/\"}", "tab_new")]
    public async Task NavigationOnAMissingSessionOpensItAtThatUrlAndSaysSo(string json, string action)
    {
        var calls = new List<PlaywrightPageTool.Arguments>();
        await using var manager = Manager(calls, _ => "succeeded");
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        var result = await manager.ExecuteAsync(agent, conversation, Parse(json), default);

        Assert.Equal("succeeded", result.Status);
        Assert.Equal(action, result.Action);
        var open = Assert.Single(calls);
        Assert.Equal("open", open.Action);
        Assert.Equal(Parse(json).Url, open.Url);
        Assert.Contains("not restored", result.Note, StringComparison.Ordinal);
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(result));
        Assert.Equal(result.Note, payload.GetProperty("note").GetString());

        Assert.Equal("succeeded", (await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"click\",\"target\":\"e1\"}"), default)).Status);
        Assert.Null((await manager.ExecuteAsync(
            agent, conversation, Parse("{\"action\":\"goto\",\"url\":\"https://example.com/b\"}"), default)).Note);
        Assert.Equal(["open", "click", "goto"], calls.Select(call => call.Action));
    }

    [Fact]
    public async Task FailedNavigationOpenIsCleanedUpAndReportedAsTheNavigation()
    {
        var calls = new List<PlaywrightPageTool.Arguments>();
        await using var manager = Manager(calls, action => action == "open" ? "failed" : "succeeded");
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        var result = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"goto\",\"url\":\"http://127.0.0.1:8944/\"}"), default);

        Assert.Equal("failed", result.Status);
        Assert.Equal("goto", result.Action);
        Assert.Null(result.Note);
        Assert.Equal(["open", "close"], calls.Select(call => call.Action));
        var click = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"click\",\"target\":\"e1\"}"), default);
        Assert.Equal("failed", click.Status);
        Assert.Equal(["open", "close"], calls.Select(call => call.Action));
    }

    [Fact]
    public async Task StatusOfAMissingSessionAnswersAndPageActionsExplainHowToReopen()
    {
        var calls = new List<PlaywrightPageTool.Arguments>();
        await using var manager = Manager(calls, _ => "succeeded");
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        var status = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"status\",\"session\":\"research\"}"), default);
        Assert.Equal("succeeded", status.Status);
        Assert.Equal("research", status.Session);
        Assert.False(status.Result!.Value.GetProperty("open").GetBoolean());
        Assert.NotNull(status.Note);

        var evaluate = await manager.ExecuteAsync(agent, conversation,
            Parse("{\"action\":\"evaluate\",\"code\":\"document.title\",\"session\":\"research\"}"), default);
        Assert.Equal("failed", evaluate.Status);
        Assert.Contains("'research' is not open", evaluate.Error, StringComparison.Ordinal);
        Assert.Contains("{\"action\":\"open\",\"url\":\"<page URL>\",\"session\":\"research\"}",
            evaluate.Error, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("{\"action\":\"run_code\"}", "run_code", "code")]
    [InlineData("{\"action\":\"goto\",\"session\":\"s1\"}", "goto", "url")]
    [InlineData("{\"action\":\"network\"}", "network", "state")]
    [InlineData("{\"action\":\"tab_select\"}", "tab_select", "index")]
    [InlineData("{\"action\":\"state_load\"}", "state_load", "path")]
    public void MissingRequiredFieldsShowAValidExampleAndWhatArrived(string json, string action, string field)
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(json, out _, out var error));

        Assert.StartsWith($"playwright_page action '{action}' requires '{field}'. Example: {{", error);
        var received = string.Join(", ", JsonDocument.Parse(json).RootElement.EnumerateObject()
            .Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.EndsWith($" Received fields: {received}.", error);
        Assert.Contains(PlaywrightPageTool.Example(action), error, StringComparison.Ordinal);
    }

    // The description's "Required:" matrix is the advertised contract; it must name exactly
    // the actions the parser rejects when sent alone, and each named field must be needed.
    [Fact]
    public void AdvertisedRequiredFieldsMatchTheParser()
    {
        foreach (var (definition, actions) in new[] { (PlaywrightPageTool.ToolDefinition, PlaywrightPageTool.PageActions),
                     (PlaywrightPageTool.ActDefinition, PlaywrightPageTool.ActActions),
                     (PlaywrightPageTool.InspectDefinition, PlaywrightPageTool.InspectActions) })
            AssertRequiredClauseMatchesTheParser(definition.Description, actions);
    }

    private static void AssertRequiredClauseMatchesTheParser(string description, string[] actions)
    {
        var start = description.IndexOf("Required: ", StringComparison.Ordinal) + "Required: ".Length;
        var clause = description[start..description.IndexOf(". 75s", start, StringComparison.Ordinal)];
        var advertised = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var item in clause.Split("; "))
        {
            var words = item.Split(' ', 2);
            var fields = words[1].Split(" (", 2)[0].Replace(" or ", "+", StringComparison.Ordinal).Split('+');
            foreach (var action in words[0].Split('/')) advertised.Add(action, fields);
        }

        foreach (var action in actions)
        {
            var alone = PlaywrightPageTool.TryParseArguments($"{{\"action\":\"{action}\"}}", out _, out _);
            Assert.True(alone != advertised.ContainsKey(action), action);
        }
        foreach (var (action, fields) in advertised)
        {
            var example = PlaywrightPageTool.Example(action);
            using var valid = JsonDocument.Parse(example[..(example.LastIndexOf('}') + 1)]);
            foreach (var field in fields.Where(field => valid.RootElement.TryGetProperty(field, out _)))
            {
                var without = valid.RootElement.EnumerateObject().Where(property => property.Name != field)
                    .ToDictionary(property => property.Name, property => property.Value);
                var alternatives = fields.Length > 1 && clause.Contains($"{action} {fields[0]} or", StringComparison.Ordinal);
                Assert.True(alternatives || !PlaywrightPageTool.TryParseArguments(
                    JsonSerializer.Serialize(without), out _, out _), $"{action} without {field}");
            }
        }
    }

    [Fact]
    public void EveryCorrectiveExampleIsAValidCall()
    {
        foreach (var action in PlaywrightPageTool.Actions)
        {
            var example = PlaywrightPageTool.Example(action);
            var json = example[..(example.LastIndexOf('}') + 1)];
            Assert.True(PlaywrightPageTool.TryParseArguments(json, out var parsed, out var error),
                $"{action}: {error}");
            Assert.Equal(action, parsed!.Action);
        }
    }

    [Theory]
    [InlineData("{\"action\":\"type\",\"target\":\"e4\",\"text\":\"x\"}", "use fill with target and text")]
    [InlineData("{\"action\":\"fill\",\"target\":\"e4\",\"value\":\"x\"}", "Put the text in 'text'")]
    [InlineData("{\"action\":\"find\",\"target\":\"e4\",\"text\":\"x\"}", "use snapshot with target")]
    [InlineData("{\"action\":\"state_save\",\"paths\":[\"a.json\"]}", "Use one 'path' string")]
    [InlineData("{\"action\":\"goto\",\"target\":\"https://example.com\"}", "Put the address in 'url'")]
    public void RejectedFieldsPointToTheFieldTheActionUses(string json, string hint)
    {
        Assert.False(PlaywrightPageTool.TryParseArguments(json, out _, out var error));
        Assert.Contains("Accepted fields:", error, StringComparison.Ordinal);
        Assert.Contains(hint, error, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedActionListsTheActions()
    {
        foreach (var json in new[] { "{\"action\":\"navigate\"}", "{\"action\":\"\"}", "{\"action\":null}", "{}" })
        {
            Assert.False(PlaywrightPageTool.TryParseArguments(json, out _, out var error));
            Assert.Contains("goto", error, StringComparison.Ordinal);
            Assert.Contains("run_code", error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("localhost:8944/SCRAPLOCK.html?final=1", "http://localhost:8944/SCRAPLOCK.html?final=1")]
    [InlineData("127.0.0.1:8000", "http://127.0.0.1:8000")]
    [InlineData("[::1]:3000/app", "http://[::1]:3000/app")]
    [InlineData(" https://example.com/a \n", "https://example.com/a")]
    public void UnambiguousUrlFormsAreCorrectedAndReported(string url, string expected)
    {
        var json = JsonSerializer.Serialize(new { action = "goto", url });
        Assert.True(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error), error);

        Assert.Equal(expected, arguments!.Url);
        Assert.StartsWith("url corrected:", arguments.Correction);
        ExecRuntimeHost.ValidatePlaywright(new PlaywrightRuntimeRequest(Guid.NewGuid(), Guid.NewGuid(), arguments));
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult("succeeded", "goto", "default", null, null), arguments.Correction));
        Assert.Equal(arguments.Correction, payload.GetProperty("note").GetString());
        Assert.Null(Parse("{\"action\":\"goto\",\"url\":\"http://127.0.0.1:8000/\"}").Correction);
    }

    [Fact]
    public void RuntimeWireCarriesTheSessionNoteButNotTheParserCorrection()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var corrected = Parse("{\"action\":\"goto\",\"url\":\"localhost:8000/\"}");
        var request = JsonSerializer.Serialize(
            new PlaywrightRuntimeRequest(Guid.NewGuid(), Guid.NewGuid(), corrected), web);
        Assert.DoesNotContain("orrection", request, StringComparison.Ordinal);
        var received = JsonSerializer.Deserialize<PlaywrightRuntimeRequest>(request, web)!;
        ExecRuntimeHost.ValidatePlaywright(received);
        Assert.Equal("http://localhost:8000/", received.Arguments.Url);

        var result = new PlaywrightPageResult("succeeded", "goto", "default", null, null, "opened");
        Assert.Equal(result, JsonSerializer.Deserialize<PlaywrightPageResult>(
            JsonSerializer.Serialize(result, web), web));
    }

    [Theory]
    [InlineData("file:///workspaces/2d877268-0fd3/index.html", "file: URLs are blocked", "/workspaces/2d877268")]
    [InlineData("https://user:s3cret@example.com/", "embedded credentials", "s3cret")]
    [InlineData("example.com/search?token=abc123", "Add the scheme", "abc123")]
    [InlineData("SCRAPLOCK.html", "python3 -m http.server", "SCRAPLOCK")]
    [InlineData("/SCRAPLOCK.html", "Add the scheme", "SCRAPLOCK")]
    [InlineData("javascript:alert(document.cookie)", "Other schemes", "cookie")]
    [InlineData("data:text/html,<b>secret</b>", "Other schemes", "secret")]
    public void RejectedUrlsExplainTheFixWithoutEchoingTheUrl(string url, string expected, string notEchoed)
    {
        var json = JsonSerializer.Serialize(new { action = "open", url });
        Assert.False(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error));

        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.Contains("absolute http(s) URL", error, StringComparison.Ordinal);
        Assert.DoesNotContain(notEchoed, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("click", "click is blocked by an open \"alert\" dialog with message \"boo\"; run dialog-accept or dialog-dismiss first.", "dialog_accept")]
    [InlineData("snapshot", "snapshot is blocked by an open File chooser; run upload first.", "upload for a file chooser")]
    [InlineData("click", "\"button[name=\"Sign in\"]\" does not match any elements.", "pass its ref")]
    [InlineData("dialog_accept", "dialog-accept requires an open dialog.", "No dialog or file chooser is open")]
    [InlineData("upload", "upload requires an open file chooser.", "No dialog or file chooser is open")]
    [InlineData("open", "Error: Daemon pid=1: Daemon process exited with code 1\n    throw new Error(`Unknown device \"${device}\"`);\n\nError: Unknown device \"iPhone 99\"", "Playwright preset")]
    [InlineData("evaluate", "SyntaxError: Unexpected token 'const'\n    at eval (eval at evaluate (:311:30), <anonymous>:2:38)", "one JavaScript expression")]
    [InlineData("run_code", "SyntaxError: Unexpected identifier 'page'", "one JavaScript function expression")]
    [InlineData("run_code", "TypeError: __fn__ is not a function", "one JavaScript function expression")]
    [InlineData("run_code", "ReferenceError: require is not defined", "no require or process")]
    [InlineData("run_code", "ReferenceError: window is not defined", "page.evaluate")]
    public void RecurringCliFailuresNameTheNextValidCall(string action, string error, string expected)
    {
        var payload = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult("failed", action, "default", null, error)));

        Assert.Equal(error, payload.GetProperty("error").GetString());
        Assert.Contains(expected, payload.GetProperty("guidance").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("run_code", "page.evaluate: ReferenceError: process is not defined\n    at Game.update (http://127.0.0.1:8944/a.html:9:2)")]
    [InlineData("evaluate", "SyntaxError: Unexpected token 'o', \"ok\" is not valid JSON\n    at JSON.parse (<anonymous>)")]
    public void PageOriginatedErrorsAreNotBlamedOnTheCallShape(string action, string error)
    {
        var guidance = JsonSerializer.SerializeToElement(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult("failed", action, "default", null, error))).GetProperty("guidance").GetString();

        Assert.StartsWith("Earlier page changes", guidance, StringComparison.Ordinal);
    }

    // The CLI waits less after an action than it does by default (docs/browser.md); a call of the same response must not see less.
    [Theory]
    [InlineData("""{"action":"click","target":"e1"}""", true)]
    [InlineData("""{"action":"evaluate","code":"1"}""", true)]
    [InlineData("""{"action":"run_code","code":"async page => 1"}""", true)]
    [InlineData("""{"action":"dialog_accept"}""", true)]
    [InlineData("""{"action":"fill","target":"e1","text":"a","submit":true}""", true)]
    [InlineData("""{"action":"fill","target":"e1","text":"a"}""", false)]
    [InlineData("""{"action":"press","key":"Enter"}""", true)]
    [InlineData("""{"action":"press","key":"Tab"}""", false)]
    [InlineData("""{"action":"snapshot"}""", false)]
    public async Task ACallDirectlyAfterAnActionWaitsForWhatTheActionStillCauses(string action, bool waits)
    {
        var calls = new List<PlaywrightPageTool.Arguments>();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var manager = Manager(calls, _ => "succeeded", clock);
        var (agent, conversation) = (Guid.NewGuid(), Guid.NewGuid());
        Task<PlaywrightPageResult> Act(string json) => manager.ExecuteAsync(agent, conversation, Parse(json), TestContext.Current.CancellationToken);
        await Act("""{"action":"open"}""");
        await Act(action);

        var look = Act("""{"action":"console"}""");
        Assert.Equal(waits ? 1 : 0, clock.PendingTimers);
        if (waits)
        {
            clock.Advance(TimeSpan.FromMilliseconds(599));
            Assert.Equal(2, calls.Count);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Equal("succeeded", (await look).Status);
        // The wait belongs to the action, not to every later call.
        Assert.True(Act("""{"action":"snapshot"}""").IsCompleted);
        Assert.Equal(4, calls.Count);
    }

    [Fact]
    public async Task OnlyACallOfTheSameSessionThatComesTooEarlyAndMeetsThePageWaits()
    {
        var calls = new List<PlaywrightPageTool.Arguments>();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var manager = Manager(calls, _ => "succeeded", clock);
        var (agent, conversation) = (Guid.NewGuid(), Guid.NewGuid());
        Task<PlaywrightPageResult> Act(string json, Guid? other = null, CancellationToken token = default) =>
            manager.ExecuteAsync(agent, other ?? conversation, Parse(json), token);
        const string click = """{"action":"click","target":"e1"}""", look = """{"action":"snapshot"}""";
        var elsewhere = Guid.NewGuid();
        await Act("""{"action":"open"}""");
        await Act("""{"action":"open","session":"second"}""");
        await Act("""{"action":"open"}""", elsewhere);

        await Act(click);
        Assert.True(Act("""{"action":"snapshot","session":"second"}""").IsCompleted);
        Assert.True(Act(look, elsewhere).IsCompleted);
        Assert.True(Act("""{"action":"routes"}""").IsCompleted);
        // Time that has passed counts, and a wait that is cancelled sends nothing and leaves the session usable.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        var sent = calls.Count;
        using var cancellation = new CancellationTokenSource();
        var cancelled = Act(look, token: cancellation.Token);
        Assert.True(clock.HasTimerDueAt(clock.GetUtcNow() + TimeSpan.FromMilliseconds(200)));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal((sent, 0), (calls.Count, clock.PendingTimers));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.True(Act(look).IsCompleted);

        await Act(click);
        Assert.True(Act("""{"action":"close"}""").IsCompleted);
    }

    private PlaywrightSessionManager Manager(
        List<PlaywrightPageTool.Arguments> calls, Func<string, string> status, TimeProvider? clock = null)
    {
        Task<PlaywrightPageResult> Run(
            string _, Guid __, PlaywrightPageTool.Arguments arguments, CancellationToken ___)
        {
            lock (calls) calls.Add(arguments);
            var outcome = arguments.Action == "close" ? "succeeded" : status(arguments.Action);
            return Task.FromResult(new PlaywrightPageResult(
                outcome, arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null,
                outcome == "succeeded" ? null : "Error: net::ERR_CONNECTION_REFUSED"));
        }
        return new PlaywrightSessionManager(
            new OwnerWorkspace(_workspaceRoot), clock, startSweeper: false, runner: Run);
    }

    private static PlaywrightPageTool.Arguments Parse(string json)
    {
        Assert.True(PlaywrightPageTool.TryParseArguments(json, out var arguments, out var error), error);
        return arguments!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot)) Directory.Delete(_workspaceRoot, recursive: true);
    }
}
