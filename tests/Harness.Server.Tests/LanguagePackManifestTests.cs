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
            ["startup_timeout_seconds"] = 5,
            ["when_files"] = new JsonArray("fake.lint.*")
        });
        manifest["language_server"]!["idle_timeout_minutes"] = 90;
        manifest["project_checks"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "lint",
                ["name"] = "Fake lint",
                ["command"] = "${component:server}/bin/lint",
                ["args"] = new JsonArray("--cache", "${scratch}/cache", "${files}"),
                ["file_args"] = new JsonArray("--changed", "${files}"),
                ["environment"] = new JsonObject { ["FAKE_CACHE"] = "${scratch}/c", ["FAKE_ROOT"] = "${root}" },
                ["output"] = "gcc",
                ["timeout_seconds"] = 60,
                ["scope"] = "files",
                ["files"] = new JsonArray("*.fake", "Fakefile"),
                ["when_files"] = new JsonArray("fake.toml", ".fakerc*"),
                ["requires_paths"] = new JsonArray("node_modules/fake/bin.js"),
                ["config_files"] = new JsonArray(".fake-lint"),
                ["default_args"] = new JsonArray("--rules=default")
            },
            new JsonObject
            {
                ["id"] = "build",
                ["name"] = "Fake build",
                ["command"] = "${tool:node}",
                ["args"] = new JsonArray("${root}/build.js"),
                ["output"] = "cargo-json",
                ["timeout_seconds"] = 600,
                ["scope"] = "project"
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
        Assert.Equal(["fake.lint.*"], manifest.Linters[0].WhenFiles);
        Assert.Equal((90, (int?)null), (manifest.LanguageServer.IdleTimeoutMinutes, manifest.Linters[0].IdleTimeoutMinutes));
        Assert.Equal(64, manifest.Sha256.Length);
        var lint = manifest.ProjectChecks[0];
        Assert.Equal((LanguagePackCheckScope.Files, "gcc", 60), (lint.Scope, lint.Output, lint.TimeoutSeconds));
        Assert.Equal(["--changed", "${files}"], lint.FileArgs);
        Assert.Equal(["fake.toml", ".fakerc*"], lint.WhenFiles);
        Assert.Equal(["node_modules/fake/bin.js"], lint.RequiresPaths);
        Assert.Equal([".fake-lint"], lint.ConfigFiles);
        Assert.Equal(["--rules=default"], lint.DefaultArgs);
        Assert.False(lint.CompileDatabase);
        // A compile-database check passes the run's database directory in both argument lists.
        var database = Valid();
        Check(database)["compile_database"] = true;
        Check(database)["args"] = new JsonArray("-p", "${scratch}/compile-database", "${files}");
        Check(database)["file_args"] = new JsonArray("-p", "${scratch}/compile-database", "--changed", "${files}");
        Assert.True(LanguagePackManifest.Parse(System.Text.Encoding.UTF8.GetBytes(database.ToJsonString())).ProjectChecks[0].CompileDatabase);
        Assert.True(LanguagePackCatalog.LoadShipped().Find("c-cpp")!.Value.Manifest.ProjectChecks.Single().CompileDatabase);
        // Configuration files without defaults only mark the files whose change re-checks the whole root.
        var configOnly = Valid();
        Check(configOnly).Remove("default_args");
        var configured = LanguagePackManifest.Parse(System.Text.Encoding.UTF8.GetBytes(configOnly.ToJsonString())).ProjectChecks[0];
        Assert.Equal([".fake-lint"], configured.ConfigFiles);
        Assert.Empty(configured.DefaultArgs);
        Assert.True(lint.MatchesFile("Fakefile") && lint.MatchesFile("a.fake") && !lint.MatchesFile("a.txt"));
        Assert.Equal("/s/cache", manifest.Expand(lint.Args[1], "/p", "/r", scratch: "/s"));
        var build = manifest.ProjectChecks[1];
        Assert.Equal(LanguagePackCheckScope.Project, build.Scope);
        Assert.Null(build.FileArgs);
        Assert.Equal(["*.fake"], build.FilePatterns);
        Assert.True(LanguageProjectCheckRunner.MarkerMatches(".fakerc*", ".fakerc.json"));
        Assert.False(LanguageProjectCheckRunner.MarkerMatches("fake.toml", "fake.tomlx"));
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
            ("negated ignore", m => m["default_ignores"] = new JsonArray("!keep"), "$.default_ignores[0]"),
            ("linter idle grace", m => m["linters"]![0]!["idle_timeout_minutes"] = 5, "$.linters[0].idle_timeout_minutes"),
            ("server markers", m => m["language_server"]!["when_files"] = new JsonArray("x"), "$.language_server.when_files"),
            ("idle grace range", m => m["language_server"]!["idle_timeout_minutes"] = 0, "$.language_server.idle_timeout_minutes"),
            ("marker path", m => m["linters"]![0]!["when_files"] = new JsonArray("src/x"), "$.linters[0].when_files[0]"),
            ("scratch in server", m => m["language_server"]!["args"] = new JsonArray("${scratch}/x"), "$.language_server.args[0]"),
            ("files in server", m => m["language_server"]!["args"] = new JsonArray("${files}"), "$.language_server.args[0]"),
            ("unknown parser", m => Check(m)["output"] = "sarif", "$.project_checks[0].output"),
            ("unknown scope", m => Check(m)["scope"] = "package", "$.project_checks[0].scope"),
            ("check timeout", m => Check(m)["timeout_seconds"] = 601, "$.project_checks[0].timeout_seconds"),
            ("partial files argument", m => Check(m)["args"] = new JsonArray("--files=${files}"), "$.project_checks[0].args[0]"),
            ("files in project scope", m => Check(m, 1)["args"] = new JsonArray("${files}"), "$.project_checks[1].args[0]"),
            ("file args in project scope", m => Check(m, 1)["file_args"] = new JsonArray("${files}"), "$.project_checks[1].file_args"),
            ("files check without list", m => Check(m)["file_args"] = new JsonArray("--changed"), "$.project_checks[0].file_args"),
            ("files in default args", m => Check(m)["default_args"] = new JsonArray("${files}"), "$.project_checks[0].default_args[0]"),
            ("defaults without config", m => Check(m).Remove("config_files"), "$.project_checks[0].config_files"),
            ("file placeholder in check", m => Check(m, 1)["args"] = new JsonArray("${file}"), "$.project_checks[1].args[0]"),
            ("traversing required path", m => Check(m)["requires_paths"] = new JsonArray("../x"), "$.project_checks[0].requires_paths[0]"),
            ("duplicate check id", m => Check(m, 1)["id"] = "lint", "$.project_checks"),
            ("reserved check id", m => Check(m, 1)["id"] = "language-server", "$.project_checks[1].id"),
            ("three checks", m => m["project_checks"]!.AsArray().Add(Check(m, 1).DeepClone()), "$.project_checks"),
            ("unknown check property", m => Check(m)["parallel"] = true, "$.project_checks[0].parallel"),
            ("bad check pattern", m => Check(m)["files"] = new JsonArray("src/*.fake"), "$.project_checks[0].files[0]"),
            ("compile database flag text", m => Check(m)["compile_database"] = "yes", "$.project_checks[0].compile_database"),
            ("compile database without its directory", m => Check(m)["compile_database"] = true, "$.project_checks[0].compile_database"),
            ("compile database missing from file args", m =>
            {
                Check(m)["compile_database"] = true;
                Check(m)["args"] = new JsonArray("-p", "${scratch}/compile-database", "${files}");
            }, "$.project_checks[0].compile_database"),
            ("compile database for a project check", m =>
            {
                Check(m, 1)["compile_database"] = true;
                Check(m, 1)["args"] = new JsonArray("-p", "${scratch}/compile-database");
            }, "$.project_checks[1].compile_database")
        ];
        return cases.Select(item => new object[] { item.Name, item.Mutate, item.Path });
    }

    private static JsonObject Component(JsonObject manifest) => manifest["components"]![0]!.AsObject();

    private static JsonObject Check(JsonObject manifest, int index = 0) => manifest["project_checks"]![index]!.AsObject();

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
        Assert.Equal(["bash", "c-cpp", "csharp", "go", "json", "python", "rust", "typescript", "yaml"], catalog.Packs.Select(pack => pack.Manifest.Id));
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

    [Fact]
    public void TheCatalogueBoundsTheProjectDiagnosticsRowsOfAWorktree()
    {
        // One language-server row per pack plus its project checks (at most two each).
        var shipped = LanguagePackCatalog.LoadShipped().Packs;
        Assert.True(shipped.Sum(pack => 1 + pack.Manifest.ProjectChecks.Count) <= ProjectDiagnostics.MaximumChecksPerAnalysis);
        var pack = LanguagePackManifest.Parse(System.Text.Encoding.UTF8.GetBytes(Valid().ToJsonString()));
        var rows = 1 + pack.ProjectChecks.Count;
        var fits = Enumerable.Range(0, ProjectDiagnostics.MaximumChecksPerAnalysis / rows)
            .Select(index => (pack with { Id = $"p{index}" }, Array.Empty<byte>())).ToArray();
        Assert.Equal(fits.Length, new LanguagePackCatalog(fits).Packs.Count);
        Assert.Contains("more than", Assert.Throws<InvalidOperationException>(() =>
            new LanguagePackCatalog(fits.Append((pack with { Id = "over" }, Array.Empty<byte>())))).Message);
    }

    // The Settings runtime panel (web/src/languagePacks.ts readLanguagePackRuntime) requires every one of these
    // fields; a session without agentId made the whole panel fail to load.
    [Fact]
    public void RuntimeSessionsCarryEveryFieldTheSettingsPanelReads()
    {
        var agent = Guid.NewGuid();
        var started = DateTimeOffset.Parse("2026-11-06T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var key in new[] { $"agent:{agent:D}", $"worktree:{agent:D}:{Guid.NewGuid():D}:{Guid.NewGuid():D}:build" })
        {
            var view = JsonSerializer.SerializeToNode(LanguagePackEndpoints.SessionView(new("rust", "2026.10.28", key, "running",
                1024, started, started, 0, 2, null)), JsonSerializerOptions.Web)!.AsObject();
            Assert.Equal(["packId", "packVersion", "root", "agentId", "state", "rssBytes", "startedAt", "lastUsedAt", "restarts",
                "openDocuments", "error"], view.Select(field => field.Key));
            Assert.Equal(agent, view["agentId"]!.GetValue<Guid>());
            Assert.Equal(key.Split(':')[0], view["root"]!.GetValue<string>());
        }
    }
}
