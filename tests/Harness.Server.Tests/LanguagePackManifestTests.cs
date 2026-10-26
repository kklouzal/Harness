using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LanguagePackManifestTests
{
    private static LanguagePackManifest Parse(JsonObject manifest) =>
        LanguagePackManifest.Parse(JsonSerializer.SerializeToUtf8Bytes(manifest));

    private static JsonObject Valid()
    {
        var manifest = LanguagePackTestKit.Manifest(formatter: LanguagePackTestKit.Formatter("stdin"));
        manifest["toolchain"] = new JsonObject
        {
            ["path"] = new JsonArray("${component:server}/bin"),
            ["environment"] = new JsonObject { ["FAKE_ROOT"] = "${component:server}" }
        };
        manifest["default_ignores"] = new JsonArray("build/", "*.o");
        manifest["notes"] = "Run the fake build with exec.";
        manifest["linters"] = new JsonArray(new JsonObject
        {
            ["id"] = "fake-lint",
            ["command"] = "${tool:node}",
            ["args"] = new JsonArray("${component:server}/fake-lsp-server.mjs"),
            ["memory_limit_mib"] = 128,
            ["startup_timeout_seconds"] = 5
        });
        return manifest;
    }

    [Fact]
    public void AValidManifestParsesExpandsPlaceholdersAndMatchesFiles()
    {
        var manifest = Parse(Valid());
        Assert.Equal(("fake", "1", 1L), (manifest.Id, manifest.Version, manifest.DownloadBytes));
        Assert.Equal("fake", manifest.LanguageIdFor("main.fake"));
        Assert.Null(manifest.LanguageIdFor("main.fake.bak"));
        Assert.Null(manifest.LanguageIdFor(".fake"));
        Assert.Equal("/p/components/server/x", manifest.Expand("${component:server}/x", "/p"));
        Assert.Equal(LanguagePackTestKit.NodePath, manifest.Expand("${tool:node}", "/p"));
        Assert.Equal("/r/a.fake", manifest.Expand("${root}/a.fake", "/p", "/r"));
        Assert.Equal(LanguagePackFormatterMode.Stdin, manifest.Formatter!.Mode);
        Assert.Equal("fake-lint", Assert.Single(manifest.Linters).Id);
        Assert.Equal(64, manifest.Sha256.Length);
    }

    public static IEnumerable<object[]> Invalid()
    {
        (string Name, Action<JsonObject> Mutate, string Path)[] cases =
        [
            ("unknown property", m => m["extra"] = 1, "$.extra"),
            ("wrong schema", m => m["schema"] = "harness.language-pack/2", "$.schema"),
            ("bad id", m => m["id"] = "Fake", "$.id"),
            ("dotted version", m => m["version"] = "1..2", "$.version"),
            ("http artifact", m => Component(m)["artifact"]!["url"] = "http://example.invalid/x.tgz", "$.components[0].artifact.url"),
            ("credentialed url", m => Component(m)["artifact"]!["url"] = "https://u:p@example.invalid/x.tgz", "$.components[0].artifact.url"),
            ("upper-case sha", m => Component(m)["artifact"]!["sha256"] = LanguagePackTestKit.ZeroSha.ToUpperInvariant().Replace('0', 'A'), "$.components[0].artifact.sha256"),
            ("unknown archive", m => Component(m)["artifact"]!["archive"] = "tar.xz", "$.components[0].artifact.archive"),
            ("traversing prefix", m => Component(m)["artifact"]!["strip_prefix"] = "../x/", "$.components[0].artifact.strip_prefix"),
            ("zero bytes", m => Component(m)["artifact"]!["bytes"] = 0, "$.components[0].artifact.bytes"),
            ("traversing executable", m => Component(m)["executables"] = new JsonArray("../bin/x"), "$.components[0].executables[0]"),
            ("undeclared component", m => m["language_server"]!["command"] = "${component:missing}/x", "$.language_server.command"),
            ("undeclared tool", m => m["language_server"]!["command"] = "${tool:python}", "$.language_server.command"),
            ("bare command", m => m["language_server"]!["command"] = "/usr/bin/node", "$.language_server.command"),
            ("unknown placeholder", m => m["language_server"]!["args"] = new JsonArray("${home}/x"), "$.language_server.args[0]"),
            ("file outside formatter", m => m["language_server"]!["args"] = new JsonArray("${file}"), "$.language_server.args[0]"),
            ("reserved variable", m => m["language_server"]!["environment"] = new JsonObject { ["PATH"] = "/x" }, "$.language_server.environment.PATH"),
            ("loader variable", m => m["language_server"]!["environment"] = new JsonObject { ["LD_PRELOAD"] = "/x" }, "$.language_server.environment.LD_PRELOAD"),
            ("memory limit", m => m["language_server"]!["memory_limit_mib"] = 10, "$.language_server.memory_limit_mib"),
            ("in-place without file", m => m["formatter"]!["mode"] = "in_place", "$.formatter.args"),
            ("duplicate pattern", m => m["files"]!.AsArray().Add(new JsonObject { ["pattern"] = "*.fake", ["language_id"] = "fake" }), "$.files"),
            ("path pattern", m => m["files"]![0]!["pattern"] = "src/*.fake", "$.files[0].pattern"),
            ("toolchain outside component", m => m["toolchain"] = new JsonObject { ["path"] = new JsonArray("/usr/bin") }, "$.toolchain.path[0]"),
            ("relative requirement", m => m["requires"]![0]!["path"] = "node", "$.requires[0].path"),
            ("negated ignore", m => m["default_ignores"] = new JsonArray("!keep"), "$.default_ignores[0]")
        ];
        return cases.Select(item => new object[] { item.Name, item.Mutate, item.Path });
    }

    private static JsonObject Component(JsonObject manifest) => manifest["components"]![0]!.AsObject();

    [Theory]
    [MemberData(nameof(Invalid))]
    public void InvalidManifestsAreRejectedWithTheirJsonPath(string name, Action<JsonObject> mutate, string path)
    {
        var manifest = Valid();
        mutate(manifest);
        var failure = Assert.Throws<LanguagePackManifestException>(() => Parse(manifest));
        Assert.True(failure.JsonPath.StartsWith(path, StringComparison.Ordinal), $"{name}: {failure.Message}");
    }

    [Fact]
    public void DuplicateNestedPropertiesAndNonJsonAreRejected()
    {
        var text = JsonSerializer.Serialize(Valid()).Replace("\"language\":\"Fake\"", "\"language\":\"Fake\",\"language\":\"Other\"");
        Assert.Contains("declared twice", Assert.Throws<LanguagePackManifestException>(() =>
            LanguagePackManifest.Parse(System.Text.Encoding.UTF8.GetBytes(text))).Message);
        Assert.Throws<LanguagePackManifestException>(() => LanguagePackManifest.Parse("{"u8));
        Assert.Throws<LanguagePackManifestException>(() => LanguagePackManifest.Parse(new byte[LanguagePackManifest.MaximumManifestBytes + 1]));
    }

    [Fact]
    public void ShippedPacksAreValidPinnedAndMutuallyCompatible()
    {
        var catalog = LanguagePackCatalog.LoadShipped();
        Assert.Equal(["c-cpp", "csharp", "python", "typescript"], catalog.Packs.Select(pack => pack.Manifest.Id));
        foreach (var (manifest, bytes) in catalog.Packs)
        {
            Assert.Equal(manifest.Sha256, LanguagePackManifest.Parse(bytes).Sha256);
            Assert.All(manifest.Components, component =>
            {
                Assert.StartsWith("https://", component.Artifact.Url);
                Assert.Matches("^[0-9a-f]{64}$", component.Artifact.Sha256);
                Assert.NotEmpty(component.Licence);
            });
            LanguagePackInstaller.RejectConflicts(manifest, catalog.Packs.Select(pack => pack.Manifest).Where(other => other.Id != manifest.Id));
        }
    }
}
