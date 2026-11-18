using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in request-template dump for the tool-advertisement tuning campaign (review/tool-tuning-20261117). For each surface it
// assembles what a fresh conversation's run sends: the agent prompt through CodingOverlay.EffectiveSystemPrompt (member,
// voice, multi-user and coding blocks), HarnessTranscript.CreateConversation (compaction awareness), the run's catalogue
// from HarnessToolCatalog.ForConversation, the context status frame from RuntimeContextStatusService.Create (with the
// ToolUseNudge for that catalogue) as a persisted system-role frame before each user input, and then sends one reference
// exchange through OpenAiChatTransport with production's TensorFold configuration. A handler captures the
// /v1/chat/completions body (it is never forwarded); model-profile discovery reaches the real server, so the thinking
// control is the one the server's profile selects for effort "off" (the Claudia voice binding's; the campaign runs thinking off). The Python runner (review/tool-tuning-20261117/tools/tt.py) builds
// case requests from these templates and checks it reproduces each captured reference body byte for byte.
// Env: HARNESS_TEST_TT_OUTPUT (directory), HARNESS_TEST_TENSORFOLD_BASE_URL, HARNESS_TEST_TENSORFOLD_MODEL and optionally
// HARNESS_TEST_TT_PERSONAS (directory of <persona>.txt agent prompts;
// a missing file falls back to "You are a helpful assistant.", the prompt of production's Assistant agents).
public sealed class ToolTuningRequestLiveTests
{
    internal const string ReferenceSnapshotUtc = "2026-11-17T00:42:00Z";
    internal const string ReferenceTimeZone = "America/Denver";
    internal const int ContextMaximum = 262_144;
    private static readonly UTF8Encoding Utf8 = new(false);

    private sealed record Surface(string Name, string Persona, bool Subagent = false, bool Cloak = false, bool Voice = false,
        bool MultiUser = false, bool Coding = false, bool Nodes = false, bool Audio = false, bool Ssh = false, bool Language = false,
        bool Ebay = false, bool Delegates = false, bool MemoryLookups = true);

    // Production availability (2026-11-16): audio generation configured; node tools for unfixed conversations (2 active
    // devices); no SSH hosts, language packs, eBay keyset or MCP servers. "extras" exists only to measure those tools.
    private static readonly Surface[] Surfaces =
    [
        new("web", "Assistant", Nodes: true, Audio: true),
        new("cloak_text", "Byte", Cloak: true, Audio: true),
        // The AI Forum binding keeps allow_memory_lookups off, so its runs lose the retrieval tools (MultiUserMemoryLookups);
        // Claudia Voice allows them.
        new("cloak_multi", "Byte", Cloak: true, MultiUser: true, Audio: true, MemoryLookups: false),
        new("cloak_voice", "Claudia", Cloak: true, Voice: true, MultiUser: true, Audio: true),
        new("subagent", "Assistant", Subagent: true, Nodes: true, Audio: true),
        new("coding", "Assistant", Coding: true, Nodes: true, Audio: true),
        new("extras", "Assistant", Nodes: true, Audio: true, Ssh: true, Language: true, Ebay: true),
    ];

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Capture : DelegatingHandler
    {
        internal byte[]? Body;
        internal Capture() : base(new HttpClientHandler()) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                Body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // Synthetic devices and hosts that the case bank names: a node frame (NodeFrames.Content, as NodeToolService renders an
    // unfixed conversation's) where node tools are offered, and the SSH frame (SshTool.FrameContent) where ssh is.
    private static IReadOnlyList<string> InputFrames(Surface surface)
    {
        List<string> frames = [];
        if (surface.Nodes)
            frames.Add(NodeFrames.Content(true, null, false, NodeScopes.AnyDevice,
            [
                new(NodeTarget.HarnessName, true, false, false, null, [], false, null),
                new("workstation", true, false, false, "windows", ["pwsh", "cmd"], true, null, ["C:\\Users\\sam\\Projects"]),
                new("laptop", true, false, false, "linux", ["bash"], true, null, ["/home/sam/work"]),
            ], modelSeesImages: true, modelSeesVideo: true)!);
        if (surface.Ssh)
        {
            static SshHostRecord Host(string name, string address, string platform, string[] tags) => new(Guid.Empty, name, address, 22,
                "admin", Guid.Empty, "main", platform, tags, "", true, new("ssh-ed25519", [1], "SHA256:x", DateTimeOffset.UnixEpoch),
                null, null, null, null, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
            frames.Add(SshTool.FrameContent(
            [
                Host("web-01", "192.0.2.15", "linux", ["prod", "web"]),
                Host("db-01", "192.0.2.16", "linux", ["prod", "db"]),
                Host("nas-1", "192.0.2.20", "linux", ["storage"]),
                Host("router-1", "192.0.2.1", "routeros", ["network"]),
            ])!);
        }
        return frames;
    }

    [Fact]
    public async Task DumpSurfaceTemplates()
    {
        var outputDirectory = Environment.GetEnvironmentVariable("HARNESS_TEST_TT_OUTPUT");
        var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
        var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
        var personas = Environment.GetEnvironmentVariable("HARNESS_TEST_TT_PERSONAS");
        if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
            Assert.Skip("Set HARNESS_TEST_TT_OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(outputDirectory);
        Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
        // Production's GB10 provider configuration (providers.configuration, without the base URL it repeats).
        var provider = new ProviderConfig(Guid.NewGuid(), null, "GB10 LLM", ProviderTypes.TensorFold, baseUrl!, model!,
            TimeSpan.FromMinutes(20), true, 0, ConfigurationJson: """{"thinkingTopLevel": false}""");
        var status = new RuntimeContextStatusService(new FixedClock(DateTimeOffset.Parse(ReferenceSnapshotUtc, CultureInfo.InvariantCulture)),
            timeZoneId: ReferenceTimeZone);

        var index = new JsonArray();
        foreach (var surface in Surfaces)
        {
            var personaFile = personas is null ? null : Path.Combine(personas, surface.Persona + ".txt");
            var agentPrompt = personaFile is not null && File.Exists(personaFile)
                ? (await File.ReadAllTextAsync(personaFile, token)).TrimEnd('\n')
                : "You are a helpful assistant.";
            var coding = surface.Coding ? new CodingOverlayContext("demo-app", "harness/demo-app-1", "main", Guid.Empty, false) : null;
            var systemPrompt = CodingOverlay.EffectiveSystemPrompt(agentPrompt, surface.Subagent, coding,
                multiUserChannel: surface.MultiUser, delegates: surface.Delegates, voiceChannel: surface.Voice);
            var tools = ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(surface.Subagent, surface.Cloak, surface.Coding,
                surface.Language, surface.Voice, surface.Nodes, surface.Ssh, surface.Audio, surface.Delegates, surface.Coding, surface.Ebay),
                surface.MemoryLookups ? ChannelToolSwitches.Empty : MultiUserMemoryLookups.RetrievalTools.ToHashSet(StringComparer.Ordinal));
            var frame1 = status.Create(11_111, ContextMaximum, ExecutionResourceBudget.Unknown, tools, multiUserChannel: surface.MultiUser);
            var frame2 = status.Create(22_222, ContextMaximum, ExecutionResourceBudget.Unknown, tools, multiUserChannel: surface.MultiUser);
            var prefix = surface.MultiUser ? "[user: Ann]: " : "";
            var inputFrames = InputFrames(surface);
            var firstInput = inputFrames.Aggregate(prefix + "Reference turn one: \"quoted\" <tag> & 'apostrophe' + café ✓",
                (current, frame) => frame + "\n\n" + current);
            List<HarnessMessage> messages = HarnessTranscript.CreateConversation(systemPrompt, null, null, [], []);
            messages.AddRange(
            [
                HarnessMessage.PersistedRuntimeStatus(frame1),
                HarnessMessage.User(firstInput),
                HarnessMessage.Assistant(null, [new HarnessToolCall("call_ref_1", tools[0].Name, """{"a":"b"}""")]),
                HarnessMessage.ToolResult("call_ref_1", """{"status":"ok","note":"reference result"}"""),
                HarnessMessage.Assistant("Reference reply one."),
                HarnessMessage.PersistedRuntimeStatus(frame2),
                HarnessMessage.User(prefix + "Reference turn two."),
            ]);
            var capture = new Capture();
            var factory = new Factory(capture);
            var transport = new OpenAiChatTransport(factory, new ThinkingControlDiscovery(factory));
            await Assert.ThrowsAsync<ProviderHttpStatusException>(() => transport.CompleteStreamingWithToolsAsync(provider, "TensorFold",
                messages, 4096, "auto", tools, _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask, _ => ValueTask.CompletedTask,
                _ => { }, token, OpenAiChatTelemetryDialect.TensorFold, null, default, -1, "thinking_budget", "off"));
            Assert.NotNull(capture.Body);
                        var template = new JsonObject
            {
                ["surface"] = surface.Name,
                ["persona"] = surface.Persona,
                ["personaSource"] = personaFile is not null && File.Exists(personaFile) ? "file" : "synthetic",
                ["flags"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(surface)),
                ["snapshotUtc"] = ReferenceSnapshotUtc,
                ["timeZone"] = ReferenceTimeZone,
                ["contextMaximum"] = ContextMaximum,
                ["referenceUtilization"] = new JsonArray(11_111, 22_222),
                ["referenceMultiUserPrefix"] = prefix,
                // User-carrier frames at the first run's input, innermost first (recorded only when changed in the window).
                ["inputFrames"] = new JsonArray(inputFrames.Select(frame => (JsonNode)frame!).ToArray()),
            };
            // The captured body stays byte-exact beside its description (the runner compares bytes).
            await File.WriteAllBytesAsync(Path.Combine(outputDirectory, surface.Name + ".request.json"), capture.Body, token);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, surface.Name + ".json"), template.ToJsonString(), Utf8, token);
            index.Add(new JsonObject { ["surface"] = surface.Name, ["tools"] = tools.Count, ["bytes"] = capture.Body.Length });
        }
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "index.json"), index.ToJsonString(), Utf8, token);
    }
}
