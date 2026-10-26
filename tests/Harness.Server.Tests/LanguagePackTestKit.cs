using System.Text.Json;
using System.Text.Json.Nodes;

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
            ["id"] = "server", ["name"] = "Fake server", ["version"] = "1", ["licence"] = "MIT",
            ["licence_url"] = "https://example.invalid/licence",
            ["artifact"] = new JsonObject
            {
                ["url"] = "https://example.invalid/fake.tar.gz", ["bytes"] = 1, ["sha256"] = ZeroSha, ["archive"] = "tar.gz",
                ["max_unpacked_bytes"] = 1_000_000, ["max_entries"] = 10
            }
        }),
        ["language_server"] = new JsonObject
        {
            ["id"] = "fake-ls", ["command"] = "${tool:node}",
            ["args"] = new JsonArray(new[] { "${component:server}/fake-lsp-server.mjs" }.Concat(serverArgs ?? []).Select(value => (JsonNode)value!).ToArray()),
            ["settings"] = settings,
            ["memory_limit_mib"] = memoryLimit, ["startup_timeout_seconds"] = 20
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
        ["id"] = "fake-format", ["command"] = "${tool:node}",
        ["args"] = new JsonArray(new[] { "${component:server}/fake-formatter.mjs" }.Concat(extra).Concat(mode == "in_place" ? ["${file}"] : [])
            .Select(value => (JsonNode)value!).ToArray()),
        ["mode"] = mode, ["timeout_seconds"] = 3
    };

    /// <summary>Writes a pack directly into its published layout (no download) and commits the index.</summary>
    internal static InstalledLanguagePack Publish(string toolsRoot, JsonObject manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var parsed = LanguagePackManifest.Parse(bytes);
        var files = new LanguagePackFiles(toolsRoot);
        var directory = files.PackDirectory(parsed.Id, parsed.Version);
        var server = Path.Combine(directory, "components", "server");
        Directory.CreateDirectory(server);
        File.WriteAllBytes(Path.Combine(directory, "manifest.json"), bytes);
        foreach (var script in new[] { "fake-lsp-server.mjs", "fake-formatter.mjs" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", script), Path.Combine(server, script), overwrite: true);
        var index = files.ReadIndex().Where(entry => entry.Id != parsed.Id)
            .Append(new LanguagePackIndexEntry(parsed.Id, parsed.Version, parsed.Sha256));
        files.WriteIndex(index);
        return files.ReadInstalled(new LanguagePackIndexEntry(parsed.Id, parsed.Version, parsed.Sha256));
    }
}

/// <summary>A temporary workspace root with one agent workspace and a tools root.</summary>
internal sealed class LanguageRuntimeFixture : IAsyncDisposable
{
    internal LanguageRuntimeFixture(LanguageRuntimeOptions? options = null, TimeProvider? time = null)
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("harness-language-");
        Workspaces = new WorkspaceSettings(Path.Combine(Directory.FullName, "workspaces"));
        System.IO.Directory.CreateDirectory(Workspaces.RootPath);
        AgentId = Guid.NewGuid();
        Workspace = Workspaces.EnsureAgentWorkspace(AgentId);
        ToolsRoot = Path.Combine(Directory.FullName, "tools");
        Manager = new LanguageServerManager((options ?? new LanguageRuntimeOptions()) with
        {
            UseTrustedLauncher = false,
            ToolsRoot = ToolsRoot
        }, time);
        Root = new LanguageRoot($"agent:{AgentId:D}", Workspace);
    }

    internal DirectoryInfo Directory { get; }
    internal WorkspaceSettings Workspaces { get; }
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
