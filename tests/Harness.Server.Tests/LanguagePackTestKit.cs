using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Builds published fixture packs around the deterministic fake language server.</summary>
internal static class LanguagePackTestKit
{
    internal const string ZeroSha = "0000000000000000000000000000000000000000000000000000000000000000";

    internal static string NodePath { get; } = FindNode();

    // The sandbox grants /usr (managed) or /usr and /opt (launcher), as in the execution image.
    private static string FindNode() =>
        new[] { "/usr/local/bin/node", "/usr/bin/node" }.FirstOrDefault(File.Exists)
        ?? throw new InvalidOperationException("Node.js under /usr is required by the language-runtime tests (it runs the fake language server).");

    internal static JsonObject Manifest(string id = "fake", string version = "1", string[]? serverArgs = null,
        JsonObject? formatter = null, JsonArray? linters = null, JsonObject? settings = null, int memoryLimit = 512,
        string[]? patterns = null) => DropNulls(new JsonObject
        {
            ["schema"] = "harness.language-pack/1",
            ["id"] = id,
            ["version"] = version,
            ["language"] = "Fake",
            ["summary"] = "Deterministic fixture language.",
            ["files"] = new JsonArray((patterns ?? ["*.fake"]).Select(pattern => (JsonNode)new JsonObject
            { ["pattern"] = pattern, ["language_id"] = "fake" }).ToArray()),
            ["requires"] = new JsonArray(new JsonObject { ["name"] = "node", ["path"] = NodePath }),
            ["components"] = new JsonArray(new JsonObject
            {
                ["id"] = "server",
                ["name"] = "Fake server",
                ["version"] = "1",
                ["licence"] = "MIT",
                ["licence_url"] = "https://example.invalid/licence",
                ["artifact"] = new JsonObject
                {
                    ["url"] = "https://example.invalid/fake.tar.gz",
                    ["bytes"] = 1,
                    ["sha256"] = ZeroSha,
                    ["archive"] = "tar.gz",
                    ["max_unpacked_bytes"] = 1_000_000,
                    ["max_entries"] = 10
                }
            }),
            ["language_server"] = new JsonObject
            {
                ["id"] = "fake-ls",
                ["command"] = "${tool:node}",
                ["args"] = new JsonArray(new[] { "${component:server}/fake-lsp-server.mjs" }.Concat(serverArgs ?? []).Select(value => (JsonNode)value!).ToArray()),
                ["settings"] = settings,
                ["memory_limit_mib"] = memoryLimit,
                ["startup_timeout_seconds"] = 20
            },
            ["linters"] = linters ?? new JsonArray(),
            ["formatter"] = formatter
        });

    private static JsonObject DropNulls(JsonObject item)
    {
        foreach (var key in item.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray()) item.Remove(key);
        foreach (var child in item.Select(pair => pair.Value).OfType<JsonObject>()) DropNulls(child);
        return item;
    }

    internal static JsonObject Formatter(string mode, params string[] extra) => new()
    {
        ["id"] = "fake-format",
        ["command"] = "${tool:node}",
        ["args"] = new JsonArray(new[] { "${component:server}/fake-formatter.mjs" }.Concat(extra).Concat(mode == "in_place" ? ["${file}"] : [])
            .Select(value => (JsonNode)value!).ToArray()),
        ["mode"] = mode,
        ["timeout_seconds"] = 3
    };

    /// <summary>Writes a pack directly into its published layout (no download) and commits the index.</summary>
    internal static InstalledLanguagePack Publish(string toolsRoot, JsonObject manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var parsed = LanguagePackManifest.Parse(bytes);
        var files = new LanguagePackFiles(toolsRoot);
        var entry = new LanguagePackIndexEntry(parsed.Id, parsed.Version, parsed.Sha256, $"{parsed.Version}-fixture");
        var directory = files.PackDirectory(entry);
        var server = Path.Combine(directory, "components", "server");
        Directory.CreateDirectory(server);
        File.WriteAllBytes(Path.Combine(directory, "manifest.json"), bytes);
        foreach (var script in new[] { "fake-lsp-server.mjs", "fake-formatter.mjs", "fake-check.mjs" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", script), Path.Combine(server, script), overwrite: true);
        files.ReplaceIndex(files.ReadIndex().Where(existing => existing.Id != parsed.Id).Append(entry));
        return files.ReadInstalled(entry);
    }
}

/// <summary>A temporary workspace root with one agent workspace and a tools root.</summary>
internal sealed class LanguageRuntimeFixture : IAsyncDisposable
{
    /// <param name="toolsInsideWorkspace">The managed fallback sandbox grants execute only to the workspace and
    /// /usr, so native pack binaries run from a tools root inside it (the image's launcher grants /opt).</param>
    internal LanguageRuntimeFixture(LanguageRuntimeOptions? options = null, TimeProvider? time = null, bool toolsInsideWorkspace = false)
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("harness-language-");
        Workspaces = new OwnerWorkspace(Path.Combine(Directory.FullName, "workspaces"));
        System.IO.Directory.CreateDirectory(Workspaces.RootPath);
        AgentId = Guid.NewGuid();
        Workspace = Workspaces.EnsureAgentWorkspace(AgentId);
        ToolsRoot = toolsInsideWorkspace ? Path.Combine(Workspace, ".pack-tools") : Path.Combine(Directory.FullName, "tools");
        // Tests see no cgroup memory pressure unless they provide a cgroup directory.
        var configured = options ?? new LanguageRuntimeOptions();
        Manager = new LanguageServerManager(configured with
        {
            UseTrustedLauncher = false,
            ToolsRoot = ToolsRoot,
            CgroupDirectory = configured.CgroupDirectory == new LanguageRuntimeOptions().CgroupDirectory
                ? Path.Combine(Directory.FullName, "no-cgroup")
                : configured.CgroupDirectory
        }, time);
        Root = new LanguageRoot($"agent:{AgentId:D}", Workspace);
    }

    internal DirectoryInfo Directory { get; }
    internal OwnerWorkspace Workspaces { get; }
    internal Guid AgentId { get; }
    internal string Workspace { get; }
    internal string ToolsRoot { get; }
    internal LanguageServerManager Manager { get; private set; }
    internal LanguageRoot Root { get; }

    internal InstalledLanguagePack Publish(JsonObject manifest) => LanguagePackTestKit.Publish(ToolsRoot, manifest);

    internal void Write(string path, string text)
    {
        var full = Path.Combine(Workspace, path);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        try { Directory.Delete(recursive: true); }
        catch (IOException) { }
    }
}

internal sealed class ManualLanguageClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    internal void Advance(TimeSpan by) => _now += by;
}

internal sealed class TestPackSource(params InstalledLanguagePack[] packs) : ILanguagePackSource
{
    public IReadOnlyList<InstalledLanguagePack> Installed { get; set; } = packs;
}

/// <summary>The server-side client against the real sidecar endpoints (TestServer) and runtime.</summary>
internal sealed class TestSidecarRuntime(HttpClient client) : IExecRuntime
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

    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Language tools wired to in-process sidecar endpoints over a fixture.</summary>
internal sealed class LanguageToolHarness : IAsyncDisposable
{
    private readonly WebApplication _sidecar;
    internal LanguageRuntimeFixture Fixture { get; }
    internal LanguageToolService Tools { get; }
    internal InstalledLanguagePack Pack { get; }
    internal TestPackSource Source { get; }
    internal HttpClient Client => _sidecar.GetTestClient();

    private LanguageToolHarness(LanguageRuntimeFixture fixture, WebApplication sidecar, InstalledLanguagePack[] packs)
    {
        Fixture = fixture;
        _sidecar = sidecar;
        Pack = packs[0];
        Source = new TestPackSource(packs);
        Tools = new LanguageToolService(Source, new TestOwnerRuntimes(new TestSidecarRuntime(sidecar.GetTestClient())));
    }

    internal static Task<LanguageToolHarness> StartAsync(JsonObject manifest)
    {
        var fixture = new LanguageRuntimeFixture();
        return StartAsync(fixture, fixture.Publish(manifest));
    }

    internal static async Task<LanguageToolHarness> StartAsync(LanguageRuntimeFixture fixture, params InstalledLanguagePack[] packs)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
        var app = builder.Build();
        app.MapLanguageServerEndpoints(fixture.Workspaces, fixture.Manager);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new LanguageToolHarness(fixture, app, packs);
    }

    internal async Task<JsonObject> EditAsync(string path, string oldText, string newText)
    {
        var token = TestContext.Current.CancellationToken;
        var baseline = await Tools.CaptureBaselineAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Fixture.AgentId), Fixture.Workspace, path, TestContext.Current.CancellationToken);
        var result = await FileTools.EditAsync(new FileTools.EditFileArguments(path, [new(oldText, newText)], null), Fixture.Workspace, token);
        var content = await Tools.AppendAfterEditAsync(FileTools.ProviderContent(result), baseline, ExecRootDescriptor.Agent(TestWorkspaces.Owner, Fixture.AgentId), Fixture.Workspace, token);
        return JsonNode.Parse(content)!.AsObject();
    }

    internal async Task<JsonObject> CreateAsync(string path, string content, string? expected = null)
    {
        var token = TestContext.Current.CancellationToken;
        var baseline = await Tools.CaptureBaselineAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, Fixture.AgentId), Fixture.Workspace, path, TestContext.Current.CancellationToken);
        var result = await FileTools.CreateAsync(new FileTools.CreateFileArguments(path, content, expected), Fixture.Workspace, token);
        return JsonNode.Parse(await Tools.AppendAfterEditAsync(FileTools.ProviderContent(result), baseline, ExecRootDescriptor.Agent(TestWorkspaces.Owner, Fixture.AgentId), Fixture.Workspace, token))!.AsObject();
    }

    public async ValueTask DisposeAsync()
    {
        await _sidecar.DisposeAsync();
        await Fixture.DisposeAsync();
    }
}
