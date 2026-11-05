using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Real upstream artifacts, verified by the shipped manifests' pinned sizes and digests, installed by
// the real installer and run as real language servers under the managed Landlock sandbox. Set
// HARNESS_TEST_LANGUAGE_PACK_ARCHIVES to a directory holding the downloaded archives (any depth,
// file names as in the artifact URLs); nothing is downloaded by the test. On a host whose node is
// not /usr/local/bin/node the manifest's node requirement is rewritten to the host path.
public sealed class LanguagePackEndToEndTests
{
    private static readonly TimeSpan ColdWait = TimeSpan.FromSeconds(90);

    private static string Archives()
    {
        var directory = Environment.GetEnvironmentVariable("HARNESS_TEST_LANGUAGE_PACK_ARCHIVES");
        Assert.SkipWhen(string.IsNullOrEmpty(directory),
            "Set HARNESS_TEST_LANGUAGE_PACK_ARCHIVES to a directory with the pinned pack archives for real end-to-end checks.");
        return directory!;
    }

    private sealed class ArchiveHandler(string directory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = Uri.UnescapeDataString(request.RequestUri!.Segments[^1]);
            var file = Directory.EnumerateFiles(directory, name, SearchOption.AllDirectories).FirstOrDefault();
            return Task.FromResult(file is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(file)) });
        }
    }

    private static async Task<(LanguageToolHarness Harness, InstalledLanguagePack Pack, TimeSpan Install)> InstallAsync(string id)
    {
        var archives = Archives();
        var shipped = LanguagePackCatalog.LoadShipped().Find(id)!.Value;
        var bytes = shipped.Bytes;
        if (!File.Exists("/usr/local/bin/node"))
            bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("/usr/local/bin/node", LanguagePackTestKit.NodePath, StringComparison.Ordinal));
        var manifest = LanguagePackManifest.Parse(bytes);
        var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumSessions = 4, MemoryBudgetBytes = 4L << 30 },
            toolsInsideWorkspace: true);
        var installer = new LanguagePackInstaller(new LanguagePackFiles(fixture.ToolsRoot),
            new LanguagePackDownloader(new HttpMessageInvoker(new ArchiveHandler(archives))));
        var started = Stopwatch.StartNew();
        await installer.InstallAsync(manifest, bytes, new LanguagePackProgress("install", manifest.Version, manifest.DownloadBytes,
            DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        var pack = Assert.Single(installer.Files.ReadInstalled().Packs);
        return (await LanguageToolHarness.StartAsync(fixture, pack), pack, started.Elapsed);
    }

    private static void Report(string text)
    {
        TestContext.Current.TestOutputHelper!.WriteLine(text);
        if (Environment.GetEnvironmentVariable("HARNESS_TEST_LANGUAGE_PACK_REPORT") is { Length: > 0 } report)
            File.AppendAllText(report, text + Environment.NewLine);
    }

    private static async Task<(LanguageDiagnosticsResult Result, TimeSpan Elapsed)> ColdDiagnosticsAsync(LanguageToolHarness harness, string path)
    {
        var started = Stopwatch.StartNew();
        var result = await harness.Fixture.Manager.DiagnosticsAsync(harness.Fixture.Root, harness.Pack, path, false, ColdWait,
            TestContext.Current.CancellationToken);
        Report($"cold {path}: {System.Text.Json.JsonSerializer.Serialize(result)}; sessions {System.Text.Json.JsonSerializer.Serialize(harness.Fixture.Manager.Status())}");
        return (result, started.Elapsed);
    }

    private static async Task<string> ResourcesAsync(LanguageToolHarness harness)
    {
        await harness.Fixture.Manager.HousekeepAsync();
        var session = Assert.Single(harness.Fixture.Manager.Status());
        return $"state={session.State} rss={(session.RssBytes ?? 0) / 1048576.0:0.0} MiB";
    }

    private static IEnumerable<JsonNode> Items(JsonNode? array) => array?.AsArray().Select(item => item!) ?? [];

    // Installs every shipped pack exactly as published (manifest bytes unchanged) into
    // HARNESS_TEST_LANGUAGE_PACK_TOOLS when set, which then serves as the tools volume for
    // scripts/test-language-runtime.mjs; otherwise into a temporary directory.
    [Fact]
    public async Task EveryShippedPackInstallsFromItsPinnedArtifacts()
    {
        var archives = Archives();
        var kept = Environment.GetEnvironmentVariable("HARNESS_TEST_LANGUAGE_PACK_TOOLS");
        var root = string.IsNullOrEmpty(kept) ? Directory.CreateTempSubdirectory("harness-tools-").FullName : kept;
        try
        {
            var installer = new LanguagePackInstaller(new LanguagePackFiles(root),
                new LanguagePackDownloader(new HttpMessageInvoker(new ArchiveHandler(archives))));
            foreach (var (manifest, bytes) in LanguagePackCatalog.LoadShipped().Packs)
            {
                var started = Stopwatch.StartNew();
                await installer.InstallAsync(manifest, bytes, new LanguagePackProgress("install", manifest.Version, manifest.DownloadBytes,
                    DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
                Report($"installed {manifest.Id} {manifest.Version}: {manifest.DownloadBytes / 1048576.0:0.0} MiB in {started.Elapsed.TotalSeconds:0.0}s");
            }
            var (packs, problems) = installer.Files.ReadInstalled();
            Assert.Empty(problems);
            Assert.Equal(["bash", "c-cpp", "csharp", "go", "json", "python", "rust", "typescript", "yaml"], packs.Select(pack => pack.Id).Order());
            foreach (var pack in packs)
                foreach (var component in pack.Manifest.Components)
                    foreach (var executable in component.Executables)
                        Assert.True(File.Exists(Path.Combine(pack.Directory, "components", component.Id, executable)));
        }
        finally
        {
            if (string.IsNullOrEmpty(kept)) LanguagePackFiles.DeleteTree(root);
        }
    }

    // The only test that downloads: the Python pack's npm and GitHub release artifacts (redirected
    // to the release CDN) through the production transport. Set HARNESS_TEST_LANGUAGE_PACK_NETWORK=1.
    [Fact]
    public async Task ThePythonPackDownloadsFromItsUpstreamReleases()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("HARNESS_TEST_LANGUAGE_PACK_NETWORK") != "1",
            "Set HARNESS_TEST_LANGUAGE_PACK_NETWORK=1 to download the Python pack from its upstream release URLs.");
        var root = Directory.CreateTempSubdirectory("harness-tools-network-").FullName;
        try
        {
            var (manifest, bytes) = LanguagePackCatalog.LoadShipped().Find("python")!.Value;
            var installer = new LanguagePackInstaller(new LanguagePackFiles(root), new LanguagePackDownloader(LanguagePackDownloader.CreateTransport()));
            var started = Stopwatch.StartNew();
            await installer.InstallAsync(manifest, bytes, new LanguagePackProgress("install", manifest.Version, manifest.DownloadBytes,
                DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
            Assert.Equal("python", Assert.Single(installer.Files.ReadInstalled().Packs).Id);
            Report($"network install python: {manifest.DownloadBytes / 1048576.0:0.0} MiB in {started.Elapsed.TotalSeconds:0.0}s");
        }
        finally
        {
            LanguagePackFiles.DeleteTree(root);
        }
    }

    [Fact]
    public async Task PythonPyrightAndRuffReportAndResolveRealProblems()
    {
        var (harness, pack, install) = await InstallAsync("python");
        await using var _ = harness;
        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":true}");
        harness.Fixture.Write("app.py", "import os\n\n\ndef total(values: list[int]) -> int:\n    return sum(values)\n");
        var (cold, coldTime) = await ColdDiagnosticsAsync(harness, "app.py");
        Assert.Equal(LanguageStatus.Ok, cold.Status);
        Assert.Contains(cold.Files[0].Diagnostics, item => item.Code == "F401");

        var started = Stopwatch.StartNew();
        var broken = await harness.EditAsync("app.py", "    return sum(values)\n", "    count: int = \"three\"\n    return sum(values)+count\n");
        var editTime = started.Elapsed;
        Report("edit: " + broken.ToJsonString());
        var diagnostics = broken["diagnostics"]!;
        Assert.Equal(LanguageStatus.Ok, diagnostics["status"]!.GetValue<string>());
        var problem = Assert.Single(Items(diagnostics["new"]), item => item["code"]?.GetValue<string>() == "reportAssignmentType");
        Assert.Equal(("error", 5), (problem["severity"]!.GetValue<string>(), problem["line"]!.GetValue<int>()));
        Assert.Equal("formatted", broken["format"]!["status"]!.GetValue<string>());
        Assert.Contains("+    return sum(values) + count", broken["format"]!["diff"]!["unified"]!.GetValue<string>());

        var fixedResult = await harness.EditAsync("app.py", "count: int = \"three\"", "count: int = 3");
        Assert.Contains(Items(fixedResult["diagnostics"]!["resolved"]), item => item["code"]?.GetValue<string>() == "reportAssignmentType");
        Assert.Empty(Items(fixedResult["diagnostics"]!["new"]));
        var (definition, found) = await harness.Tools.NavigateToolAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, harness.Fixture.AgentId), harness.Fixture.Workspace,
            new("hover", "app.py", 4, 5, null, null), TestContext.Current.CancellationToken);
        Assert.True(found, definition);
        Assert.Contains("def total", definition);
        Report($"python {pack.Version}: install {install.TotalSeconds:0.0}s; cold diagnostics {coldTime.TotalSeconds:0.00}s; " +
            $"edit+format+diagnostics {editTime.TotalSeconds:0.00}s; {await ResourcesAsync(harness)}; problem: {problem["message"]}");
    }

    [Fact]
    public async Task CClangdAndClangFormatReportAndResolveRealProblems()
    {
        var (harness, pack, install) = await InstallAsync("c-cpp");
        await using var _ = harness;
        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":[\"c-cpp\"]}");
        harness.Fixture.Write("compile_flags.txt", "-std=c17\n-Wall\n");
        harness.Fixture.Write("main.c", "#include <stdio.h>\n\nint main(void) {\n    printf(\"hi\\n\");\n    return 0;\n}\n");
        var (cold, coldTime) = await ColdDiagnosticsAsync(harness, "main.c");
        Assert.Equal(LanguageStatus.Ok, cold.Status);
        Assert.Empty(cold.Files[0].Diagnostics);

        var started = Stopwatch.StartNew();
        var broken = await harness.EditAsync("main.c", "    return 0;", "    undeclared_fn(  );\n    return 0;");
        var editTime = started.Elapsed;
        Report("edit: " + broken.ToJsonString());
        var problem = Assert.Single(Items(broken["diagnostics"]!["new"]));
        Assert.Contains("undeclared_fn", problem["message"]!.GetValue<string>());
        Assert.Equal("formatted", broken["format"]!["status"]!.GetValue<string>());
        var fixedResult = await harness.EditAsync("main.c", "  undeclared_fn();\n", ""); // clang-format's LLVM style indents by two.
        Assert.Single(Items(fixedResult["diagnostics"]!["resolved"]));
        var (symbols, ok) = await harness.Tools.NavigateToolAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, harness.Fixture.AgentId), harness.Fixture.Workspace,
            new("symbols", "main.c", 1, 1, null, null), TestContext.Current.CancellationToken);
        Assert.True(ok, symbols);
        Assert.Contains("\"main\"", symbols);
        Report($"c-cpp {pack.Version}: install {install.TotalSeconds:0.0}s; cold diagnostics {coldTime.TotalSeconds:0.00}s; " +
            $"edit+format+diagnostics {editTime.TotalSeconds:0.00}s; {await ResourcesAsync(harness)}; problem: {problem["message"]}");
    }

    [Fact]
    public async Task TypeScriptNativeServerAndPrettierReportAndResolveRealProblems()
    {
        var (harness, pack, install) = await InstallAsync("typescript");
        await using var _ = harness;
        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":true}");
        harness.Fixture.Write("tsconfig.json", "{\"compilerOptions\":{\"strict\":true,\"target\":\"es2022\",\"module\":\"nodenext\"}}\n");
        harness.Fixture.Write("src/util.ts", "export function double(value: number): number {\n  return value * 2;\n}\n");
        harness.Fixture.Write("src/main.ts", "import { double } from \"./util.js\";\n\nexport const n: number = double(2);\n");
        var (cold, coldTime) = await ColdDiagnosticsAsync(harness, "src/main.ts");
        Assert.Equal(LanguageStatus.Ok, cold.Status);
        Assert.Empty(cold.Files[0].Diagnostics);

        var started = Stopwatch.StartNew();
        var broken = await harness.EditAsync("src/main.ts", "export const n: number = double(2);", "export const n: number = 'text'");
        var editTime = started.Elapsed;
        Report("edit: " + broken.ToJsonString());
        var problem = Assert.Single(Items(broken["diagnostics"]!["new"]), item => item["code"]?.ToString() == "2322");
        Assert.Equal("error", problem["severity"]!.GetValue<string>());
        Assert.Equal("formatted", broken["format"]!["status"]!.GetValue<string>());
        var (definition, ok) = await harness.Tools.NavigateToolAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, harness.Fixture.AgentId), harness.Fixture.Workspace,
            new("definition", "src/main.ts", 1, 10, null, null), TestContext.Current.CancellationToken);
        Assert.True(ok, definition);
        Assert.Contains("src/util.ts", definition);
        var fixedResult = await harness.EditAsync("src/main.ts", "\"text\"", "double(3)");
        Assert.Equal(2, Items(fixedResult["diagnostics"]!["resolved"]).Count());
        Report($"typescript {pack.Version}: install {install.TotalSeconds:0.0}s; cold diagnostics {coldTime.TotalSeconds:0.00}s; " +
            $"edit+format+diagnostics {editTime.TotalSeconds:0.00}s; {await ResourcesAsync(harness)}; problem: {problem["message"]}");
    }

    [Fact]
    public async Task CSharpLanguageServerAndCSharpierReportAndResolveRealProblems()
    {
        // CoreCLR needs /proc, which the managed fallback sandbox does not grant (the image's launcher
        // grants it read-only); scripts/test-language-runtime.mjs runs this pack in the execution image.
        Assert.SkipWhen(!File.Exists(ExecSandbox.TrustedLauncherPath),
            "The C# pack runs only under the execution image's trusted launcher; run scripts/test-language-runtime.mjs.");
        var (harness, pack, install) = await InstallAsync("csharp");
        await using var _ = harness;
        harness.Fixture.Write(".harness/format.json", "{\"format_on_edit\":[\"csharp\"]}");
        harness.Fixture.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n" +
            "    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n</Project>\n");
        harness.Fixture.Write("App/Program.cs", "namespace App;\n\npublic static class Program\n{\n    public static int Main() => Helper.Value();\n}\n\n" +
            "internal static class Helper\n{\n    internal static int Value() => 1;\n}\n");
        var (cold, coldTime) = await ColdDiagnosticsAsync(harness, "App/Program.cs");
        Assert.Equal(LanguageStatus.Ok, cold.Status);
        Assert.DoesNotContain(cold.Files[0].Diagnostics, item => item.Severity == "error");

        var started = Stopwatch.StartNew();
        var broken = await harness.EditAsync("App/Program.cs", "internal static int Value() => 1;", "internal static int Value()   =>   \"one\";");
        var editTime = started.Elapsed;
        Report("edit: " + broken.ToJsonString());
        var problem = Assert.Single(Items(broken["diagnostics"]!["new"]), item => item["code"]?.ToString() == "CS0029");
        Assert.Equal("formatted", broken["format"]!["status"]!.GetValue<string>());
        var (references, ok) = await harness.Tools.NavigateToolAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, harness.Fixture.AgentId), harness.Fixture.Workspace,
            new("references", "App/Program.cs", 10, 25, null, null), TestContext.Current.CancellationToken);
        Assert.True(ok, references);
        Assert.Equal(2, JsonNode.Parse(references)!["locations"]!.AsArray().Count);
        var fixedResult = await harness.EditAsync("App/Program.cs", "\"one\"", "1");
        Assert.Contains(Items(fixedResult["diagnostics"]!["resolved"]), item => item["code"]?.ToString() == "CS0029");
        Report($"csharp {pack.Version}: install {install.TotalSeconds:0.0}s; cold diagnostics {coldTime.TotalSeconds:0.00}s; " +
            $"edit+format+diagnostics {editTime.TotalSeconds:0.00}s; {await ResourcesAsync(harness)}; problem: {problem["message"]}");
    }
}
