using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LanguageToolsTests
{
    [Theory]
    [InlineData("{}", null, "all", 50)]
    [InlineData("{\"path\":\"src\",\"severity\":\"error\",\"limit\":5}", "src", "error", 5)]
    public void DiagnosticsArgumentsParse(string json, string? path, string severity, int limit)
    {
        Assert.True(LanguageTools.TryParseDiagnosticsArguments(json, out var arguments, out var error), error);
        Assert.Equal(new LanguageTools.DiagnosticsArguments(path, severity, limit), arguments);
    }

    [Theory]
    [InlineData("{\"limit\":0}", "limit must be")]
    [InlineData("{\"severity\":\"fatal\"}", "severity must be")]
    [InlineData("{\"path\":\"\"}", "path must be")]
    [InlineData("{\"paths\":\"a\"}", "accepted fields: path, severity, limit")]
    [InlineData("[]", "JSON object")]
    [InlineData("{", "not valid JSON")]
    public void InvalidDiagnosticsArgumentsAreRefusedWithoutRunning(string json, string problem)
    {
        Assert.False(LanguageTools.TryParseDiagnosticsArguments(json, out _, out var error));
        Assert.Contains(problem, error);
        Assert.EndsWith("Nothing was run.", error);
    }

    [Theory]
    [InlineData("{\"action\":\"definition\",\"path\":\"a.py\",\"line\":3,\"column\":7}", true, null)]
    [InlineData("{\"action\":\"symbols\",\"path\":\"a.py\"}", true, null)]
    [InlineData("{\"action\":\"symbols\",\"path\":\"a.py\",\"query\":\"Main\"}", true, null)]
    [InlineData("{\"action\":\"rename_preview\",\"path\":\"a.py\",\"line\":1,\"new_name\":\"b\"}", true, null)]
    [InlineData("{\"action\":\"hover\",\"path\":\"a.py\"}", false, "hover requires line")]
    [InlineData("{\"action\":\"rename_preview\",\"path\":\"a.py\",\"line\":1}", false, "requires new_name")]
    [InlineData("{\"action\":\"references\",\"path\":\"a.py\",\"line\":1,\"new_name\":\"b\"}", false, "only for rename_preview")]
    [InlineData("{\"action\":\"definition\",\"path\":\"a.py\",\"line\":1,\"query\":\"x\"}", false, "only for symbols")]
    [InlineData("{\"action\":\"definition\",\"path\":\"a.py\",\"line\":0}", false, "positive integer")]
    [InlineData("{\"action\":\"apply\",\"path\":\"a.py\"}", false, "action must be one of")]
    [InlineData("{\"action\":\"definition\",\"line\":1}", false, "requires path")]
    public void NavigateArgumentsAreStrict(string json, bool valid, string? problem)
    {
        Assert.Equal(valid, LanguageTools.TryParseNavigateArguments(json, out var arguments, out var error));
        if (valid) Assert.NotNull(arguments);
        else Assert.Contains(problem!, error);
    }

    private static LanguageDiagnostic Item(string message, int line = 1, string severity = "error", string? code = "E1") =>
        new(severity, line, 1, line, 2, message, "fake", code);

    [Fact]
    public void TheDeltaIsAMultisetIgnoringPositions()
    {
        var before = new[] { Item("a", 1), Item("a", 2), Item("b", 3), Item("c", 4, "warning") };
        var after = new[] { Item("a", 10), Item("b", 30), Item("d", 5), Item("c", 6, "error") };
        var (added, resolved) = DiagnosticsDelta.Compute(before, after);
        Assert.Equal(["d", "c"], added.Select(item => item.Message));
        Assert.Equal(["a", "c"], resolved.Select(item => item.Message));
        Assert.Equal("warning", resolved[1].Severity);

        var described = DiagnosticsDelta.Describe("fake", LanguageStatus.Ok, true, before, after);
        Assert.Equal("before_edit", described["baseline"]!.GetValue<string>());
        Assert.Equal(2, described["new"]!.AsArray().Count);
        Assert.Equal(4, described["totals"]!["error"]!.GetValue<int>());
        var unknown = DiagnosticsDelta.Describe("fake", LanguageStatus.Timeout, false, null,
            Enumerable.Range(1, 40).Select(index => Item($"m{index}", index)).ToArray());
        Assert.Equal("unavailable", unknown["baseline"]!.GetValue<string>());
        Assert.Equal(LanguageToolService.MaximumNewItems, unknown["current"]!.AsArray().Count);
        Assert.Equal(15, unknown["omitted_current"]!.GetValue<int>());
        Assert.Contains("Call diagnostics", unknown["message"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("{\"format_on_edit\":true}", true, false)]
    [InlineData("{\"format_on_edit\":false}", false, false)]
    [InlineData("{\"format_on_edit\":[\"other\",\"fake\"]}", true, false)]
    [InlineData("{\"format_on_edit\":[\"other\"]}", false, false)]
    [InlineData("{\"format_on_edit\":\"yes\"}", false, true)]
    [InlineData("{\"format_on_edit\":true,\"x\":1}", false, true)]
    [InlineData("nope", false, true)]
    public void FormatSwitchIsStrict(string json, bool enabled, bool error)
    {
        var (on, failure) = LanguageToolService.ParseFormatSetting(json, "fake");
        Assert.Equal((enabled, error), (on, failure is not null));
    }

    [Fact]
    public void LanguageToolsAreAdvertisedOnlyWithInstalledPacksAndKnownForAdmission()
    {
        foreach (var child in new[] { false, true })
            foreach (var cloak in new[] { false, true })
            {
                var without = HarnessToolCatalog.ForConversation(child, cloak, false);
                var with = HarnessToolCatalog.ForConversation(child, cloak, true);
                Assert.DoesNotContain(without, tool => LanguageTools.IsKnown(tool.Name));
                Assert.Equal(without.Select(tool => tool.Name).Concat([LanguageTools.DiagnosticsName, LanguageTools.NavigateName]),
                    with.Select(tool => tool.Name));
                Assert.Same(with, HarnessToolCatalog.ForConversation(child, cloak, true));
            }
        Assert.Contains(HarnessToolCatalog.KnownTools, tool => tool.Name == LanguageTools.NavigateName);
        Assert.Same(HarnessToolCatalog.All, HarnessToolCatalog.ForConversation(false, false, false));
        Assert.Contains("file_edit", LanguageTools.NavigateToolDefinition.Description);
        Assert.Contains("not a whole-project build", LanguageTools.DiagnosticsToolDefinition.Description);
        Assert.True(LanguageTools.TryParseNavigateArguments("{\"action\":\"definition\",\"path\":\"src/app.py\",\"line\":12,\"column\":5}", out _, out _));
    }

    private sealed class Packs(params InstalledLanguagePack[] packs) : ILanguagePackSource
    {
        public IReadOnlyList<InstalledLanguagePack> Installed { get; set; } = packs;
    }

    // The server-side client against the real sidecar endpoints (TestServer) and runtime.
    private sealed class SidecarRuntime(HttpClient client) : IExecRuntime
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict };

        public async Task<T> PostLanguageRuntimeAsync<T>(string path, object request, TimeSpan budget, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(budget);
            using var response = await client.PostAsJsonAsync(path, request, deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(deadline.Token)}");
            return (await response.Content.ReadFromJsonAsync<T>(Json, deadline.Token))!;
        }

        public Task<ExecTool.ExecResult> ExecuteAsync(Guid agentId, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(Guid agentId, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly WebApplication _sidecar;
        internal LanguageRuntimeFixture Fixture { get; }
        internal LanguageToolService Tools { get; }
        internal InstalledLanguagePack Pack { get; }
        internal Packs Source { get; }
        internal HttpClient Client => _sidecar.GetTestClient();

        private Harness(LanguageRuntimeFixture fixture, WebApplication sidecar, InstalledLanguagePack pack)
        {
            Fixture = fixture;
            _sidecar = sidecar;
            Pack = pack;
            Source = new Packs(pack);
            Tools = new LanguageToolService(Source, new SidecarRuntime(sidecar.GetTestClient()));
        }

        internal static async Task<Harness> StartAsync(JsonObject manifest)
        {
            var fixture = new LanguageRuntimeFixture();
            var pack = fixture.Publish(manifest);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
            var app = builder.Build();
            app.MapLanguageServerEndpoints(fixture.Workspaces, fixture.Manager);
            await app.StartAsync(TestContext.Current.CancellationToken);
            return new Harness(fixture, app, pack);
        }

        internal async Task<JsonObject> EditAsync(string path, string oldText, string newText)
        {
            var token = TestContext.Current.CancellationToken;
            var baseline = await Tools.CaptureBaselineAsync(Fixture.Workspace, path, token);
            var result = await FileTools.EditAsync(new FileTools.EditFileArguments(path, [new(oldText, newText)], null), Fixture.Workspace, token);
            var content = await Tools.AppendAfterEditAsync(FileTools.ProviderContent(result), baseline, Fixture.AgentId, Fixture.Workspace, token);
            return JsonNode.Parse(content)!.AsObject();
        }

        internal async Task<JsonObject> CreateAsync(string path, string content, string? expected = null)
        {
            var token = TestContext.Current.CancellationToken;
            var baseline = await Tools.CaptureBaselineAsync(Fixture.Workspace, path, token);
            var result = await FileTools.CreateAsync(new FileTools.CreateFileArguments(path, content, expected), Fixture.Workspace, token);
            return JsonNode.Parse(await Tools.AppendAfterEditAsync(FileTools.ProviderContent(result), baseline, Fixture.AgentId, Fixture.Workspace, token))!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            await _sidecar.DisposeAsync();
            await Fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task EditsReportANewAndResolvedDiagnosticsDeltaThroughTheSidecarWire()
    {
        await using var harness = await Harness.StartAsync(LanguagePackTestKit.Manifest());
        var created = await harness.CreateAsync("src/a.fake", "ok\nERROR: first\n");
        var diagnostics = created["diagnostics"]!;
        Assert.Equal((LanguageStatus.Ok, "before_edit", true), (diagnostics["status"]!.GetValue<string>(),
            diagnostics["baseline"]!.GetValue<string>(), diagnostics["complete"]!.GetValue<bool>()));
        var added = Assert.Single(diagnostics["new"]!.AsArray())!;
        Assert.Equal(("error", 2, 8, "first", "fake", "E1"), (added["severity"]!.GetValue<string>(), added["line"]!.GetValue<int>(),
            added["column"]!.GetValue<int>(), added["message"]!.GetValue<string>(), added["source"]!.GetValue<string>(), added["code"]!.GetValue<string>()));

        var edited = await harness.EditAsync("src/a.fake", "ERROR: first", "WARN: second");
        Assert.Equal("success", edited["outcome"]!.GetValue<string>());
        Assert.Equal("second", Assert.Single(edited["diagnostics"]!["new"]!.AsArray())!["message"]!.GetValue<string>());
        Assert.Equal("first", Assert.Single(edited["diagnostics"]!["resolved"]!.AsArray())!["message"]!.GetValue<string>());
        Assert.Equal(1, edited["diagnostics"]!["totals"]!["warning"]!.GetValue<int>());
        Assert.Null(edited["format"]);

        // A file changed outside the file tools, then edited: the before-edit text is the baseline.
        File.WriteAllText(Path.Combine(harness.Fixture.Workspace, "src/a.fake"), "WARN: second\nERROR: outside\n");
        var again = await harness.EditAsync("src/a.fake", "ERROR: outside", "ERROR: renamed");
        Assert.Equal("renamed", Assert.Single(again["diagnostics"]!["new"]!.AsArray())!["message"]!.GetValue<string>());
        Assert.Equal("outside", Assert.Single(again["diagnostics"]!["resolved"]!.AsArray())!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnhandledFilesFailedEditsAndUnavailableRuntimesLeaveResultsExplicit()
    {
        await using var harness = await Harness.StartAsync(LanguagePackTestKit.Manifest());
        var plain = await harness.CreateAsync("notes.txt", "ERROR: not code\n");
        Assert.Null(plain["diagnostics"]);
        var conflict = await harness.EditAsync("missing.fake", "a", "b");
        Assert.Null(conflict["diagnostics"]);

        var unavailable = new LanguageToolService(harness.Source, new SidecarRuntime(new HttpClient(new FailingHandler()) { BaseAddress = new Uri("http://sidecar/") }));
        var token = TestContext.Current.CancellationToken;
        var baseline = await unavailable.CaptureBaselineAsync(harness.Fixture.Workspace, "b.fake", token);
        var created = await FileTools.CreateAsync(new FileTools.CreateFileArguments("b.fake", "x\n"), harness.Fixture.Workspace, token);
        var content = JsonNode.Parse(await unavailable.AppendAfterEditAsync(FileTools.ProviderContent(created), baseline,
            harness.Fixture.AgentId, harness.Fixture.Workspace, token))!;
        Assert.Equal("success", content["outcome"]!.GetValue<string>());
        Assert.Equal(LanguageStatus.Unavailable, content["diagnostics"]!["status"]!.GetValue<string>());
        Assert.Contains("language service is unavailable", content["diagnostics"]!["message"]!.GetValue<string>());
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    [Theory]
    [InlineData("stdin")]
    [InlineData("in_place")]
    public async Task EnabledFormattingRewritesReportsTheNewShaAndDiffAndDiagnosesTheFormattedText(string mode)
    {
        await using var harness = await Harness.StartAsync(LanguagePackTestKit.Manifest(formatter: LanguagePackTestKit.Formatter(mode)));
        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":[\"fake\"]}");
        var created = await harness.CreateAsync("a.fake", "x   \nERROR: e  \n");
        var format = created["format"]!;
        Assert.Equal(("formatted", true), (format["status"]!.GetValue<string>(), format["formatted"]!.GetValue<bool>()));
        var onDisk = File.ReadAllText(Path.Combine(harness.Fixture.Workspace, "a.fake"));
        Assert.Equal("x\nERROR: e\n", onDisk);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(onDisk))).ToLowerInvariant(),
            format["sha256"]!.GetValue<string>());
        Assert.Contains("-x   ", format["diff"]!["unified"]!.GetValue<string>());
        Assert.Equal(2, format["diff"]!["removed"]!.GetValue<int>());
        // Diagnostics describe the formatted file: the message lost its trailing spaces.
        Assert.Equal("e", Assert.Single(created["diagnostics"]!["new"]!.AsArray())!["message"]!.GetValue<string>());

        var unchanged = await harness.EditAsync("a.fake", "x\n", "y\n");
        Assert.Equal("unchanged", unchanged["format"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task FormatterFailuresAndBadSwitchesKeepTheEdit()
    {
        await using var harness = await Harness.StartAsync(LanguagePackTestKit.Manifest(formatter: LanguagePackTestKit.Formatter("stdin", "--fail")));
        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":true}");
        var failed = await harness.CreateAsync("a.fake", "x  \n");
        Assert.Equal((LanguageStatus.Failed, false), (failed["format"]!["status"]!.GetValue<string>(), failed["format"]!["formatted"]!.GetValue<bool>()));
        Assert.Contains("kept unformatted", failed["format"]!["error"]!.GetValue<string>());
        Assert.Equal("x  \n", File.ReadAllText(Path.Combine(harness.Fixture.Workspace, "a.fake")));

        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":\"always\"}");
        var misconfigured = await harness.CreateAsync("b.fake", "y\n");
        Assert.Equal("config_error", misconfigured["format"]!["status"]!.GetValue<string>());
        Assert.NotNull(misconfigured["diagnostics"]);
    }

    [Fact]
    public async Task TheDiagnosticsAndNavigateToolsRouteByPackAndReportUnsupportedFiles()
    {
        await using var harness = await Harness.StartAsync(LanguagePackTestKit.Manifest());
        var token = TestContext.Current.CancellationToken;
        harness.Fixture.Write("src/a.fake", "def go\nERROR: e1\nWARN: w1\ngo\n");
        var (file, ok) = await harness.Tools.DiagnosticsToolAsync(harness.Fixture.AgentId, harness.Fixture.Workspace,
            new("src/a.fake", "error", 10), token);
        Assert.True(ok, file);
        var parsed = JsonNode.Parse(file)!;
        var entry = Assert.Single(parsed["files"]!.AsArray())!;
        Assert.Equal("e1", Assert.Single(entry["problems"]!.AsArray())!["message"]!.GetValue<string>());
        Assert.Equal(1, entry["totals"]!["warning"]!.GetValue<int>());

        var (all, _) = await harness.Tools.DiagnosticsToolAsync(harness.Fixture.AgentId, harness.Fixture.Workspace, new(null, "all", 10), token);
        Assert.Contains("not a whole-project build", JsonNode.Parse(all)!["coverage"]!.GetValue<string>());

        var (unsupported, unsupportedOk) = await harness.Tools.DiagnosticsToolAsync(harness.Fixture.AgentId, harness.Fixture.Workspace,
            new("readme.md", "all", 10), token);
        Assert.False(unsupportedOk);
        Assert.Contains("No installed language pack handles readme.md", unsupported);

        var (definition, found) = await harness.Tools.NavigateToolAsync(harness.Fixture.AgentId, harness.Fixture.Workspace,
            new("definition", "src/a.fake", 4, 1, null, null), token);
        Assert.True(found, definition);
        var location = Assert.Single(JsonNode.Parse(definition)!["locations"]!.AsArray())!;
        Assert.Equal(("src/a.fake", 1), (location["path"]!.GetValue<string>(), location["line"]!.GetValue<int>()));

        var (beyond, beyondOk) = await harness.Tools.NavigateToolAsync(harness.Fixture.AgentId, harness.Fixture.Workspace,
            new("hover", "src/a.fake", 40, 1, null, null), token);
        Assert.False(beyondOk);
        Assert.Contains("outside src/a.fake", beyond);

        harness.Source.Installed = [];
        var (none, noneOk) = await harness.Tools.NavigateToolAsync(harness.Fixture.AgentId, harness.Fixture.Workspace,
            new("hover", "src/a.fake", 1, 1, null, null), token);
        Assert.False(noneOk);
        Assert.Contains("No language pack is installed", none);
    }

    [Fact]
    public async Task SidecarEndpointsRejectMalformedRequests()
    {
        await using var harness = await Harness.StartAsync(LanguagePackTestKit.Manifest());
        var token = TestContext.Current.CancellationToken;
        var root = new { kind = "agent", agentId = harness.Fixture.AgentId };
        var pack = new { id = harness.Pack.Id, version = harness.Pack.Version };
        async Task<int> PostAsync(object body)
        {
            using var response = await harness.Client.PostAsJsonAsync("v1/language/sync", body, token);
            return (int)response.StatusCode;
        }
        Assert.Equal(400, await PostAsync(new { root, pack, path = "../x.fake", content = "x", baselineContent = (string?)null, waitMilliseconds = 10 }));
        Assert.Equal(400, await PostAsync(new { root, pack, path = "/abs.fake", content = "x", baselineContent = (string?)null, waitMilliseconds = 10 }));
        Assert.Equal(400, await PostAsync(new { root, pack, path = "a.fake", content = "x", baselineContent = (string?)null, waitMilliseconds = 60_000 }));
        Assert.Equal(400, await PostAsync(new { root = new { kind = "worktree", agentId = harness.Fixture.AgentId }, pack, path = "a.fake",
            content = "x", baselineContent = (string?)null, waitMilliseconds = 10 }));
        Assert.Equal(400, await PostAsync(new { root, pack, path = "a.fake", content = "x", baselineContent = (string?)null, waitMilliseconds = 10, extra = 1 }));
        Assert.Equal(200, await PostAsync(new { root, pack = new { id = "fake", version = "2" }, path = "a.fake", content = "x",
            baselineContent = (string?)null, waitMilliseconds = 10 }));
    }
}
