using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DeploymentConfigurationTests
{
    [Theory]
    [InlineData("deploy/kubernetes/base/server.yaml", "name: initialize-workspace-permissions", "resources:")]
    public async Task InitEntropyPipelineCannotMaskItsProducerFailure(string file, string start, string end)
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot, file));
        var section = source[(source.IndexOf(start, StringComparison.Ordinal) + start.Length)..];
        section = section[..section.IndexOf(end, StringComparison.Ordinal)];
        Assert.Matches(@"(?s)- /bin/bash\s+- -euo\s+- pipefail\s+- -c", section);
        var arguments = new[] { "-euo", "pipefail", "-c", "false | base64; printf unexpected-success" };
        var info = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(stdout, stderr);
        Assert.NotEqual(0, process.ExitCode);
        Assert.DoesNotContain("unexpected-success", await stdout, StringComparison.Ordinal);
    }

    internal static string RepositoryRoot => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

    [Fact]
    public void ShippedLoggingDefaultsSuppressRequestNoiseButKeepHarnessAndOutboundFailures()
    {
        var contentRoot = Path.Combine(RepositoryRoot, "src/Harness.Server");
        Assert.True(File.Exists(Path.Combine(contentRoot, "appsettings.json")));
        // Both the server (CreateBuilder) and execution sidecar (CreateSlimBuilder) load it from /app.
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder(
            new Microsoft.AspNetCore.Builder.WebApplicationOptions { ContentRootPath = contentRoot });
        using var app = builder.Build();
        var loggers = app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
        bool Enabled(string category, Microsoft.Extensions.Logging.LogLevel level) =>
            loggers.CreateLogger(category).IsEnabled(level);

        foreach (var category in new[]
        {
            "Microsoft.AspNetCore.Hosting.Diagnostics", "Microsoft.AspNetCore.Routing.EndpointMiddleware",
            "Microsoft.AspNetCore.Http.Result.OkObjectResult"
        })
        {
            Assert.False(Enabled(category, Microsoft.Extensions.Logging.LogLevel.Information), category);
            Assert.True(Enabled(category, Microsoft.Extensions.Logging.LogLevel.Warning), category);
        }
        Assert.True(Enabled("RunWorker", Microsoft.Extensions.Logging.LogLevel.Information));
        Assert.True(Enabled("Microsoft.Hosting.Lifetime", Microsoft.Extensions.Logging.LogLevel.Information));
        Assert.True(Enabled("System.Net.Http.HttpClient.openai.embeddings.LogicalHandler",
            Microsoft.Extensions.Logging.LogLevel.Information));
    }

    [Fact]
    public void EveryOwnedUploadProxyUsesTheCanonicalMultipartBodyBound()
    {
        var config = File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/nginx.conf"));
        var limits = Regex.Matches(config, @"(?m)^\s*client_max_body_size\s+(\d+)\s*;");
        var limit = Assert.Single(limits.Cast<Match>());
        Assert.Equal(AttachmentLimits.MaxMultipartBytes,
            long.Parse(limit.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(AttachmentLimits.MaxMultipartBytes > AttachmentLimits.MaxFileBytes);
    }

    [Fact]
    public void ReviewArtifactsAreExcludedWithoutChangingApplicationBuildInputs()
    {
        var patterns = File.ReadAllLines(Path.Combine(RepositoryRoot, ".dockerignore"))
            .Where(line => !line.StartsWith('#') && !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Trim()).ToArray();
        Assert.Contains("review", patterns);
        // Historical reports live under review/, so that one exclusion covers them all.
        Assert.Empty(Directory.GetFiles(RepositoryRoot, "CLEANUP*.md"));
        Assert.Empty(Directory.GetFiles(RepositoryRoot, "REMEDIATION*.md"));
        Assert.DoesNotContain("src", patterns);
        Assert.DoesNotContain("web", patterns);
        Assert.DoesNotContain("deploy", patterns);
        foreach (var path in new[] { "src/Harness.Server/Dockerfile", "web/Dockerfile" })
        {
            var dockerfile = File.ReadAllLines(Path.Combine(RepositoryRoot, path));
            var localCopies = dockerfile.Where(line => line.StartsWith("COPY ", StringComparison.Ordinal)
                && !line.Contains("--from=", StringComparison.Ordinal));
            Assert.NotEmpty(localCopies);
            foreach (var copy in localCopies)
            {
                Assert.DoesNotContain("review/", copy, StringComparison.Ordinal);
                Assert.DoesNotContain("CLEANUP", copy, StringComparison.Ordinal);
                Assert.DoesNotContain("REMEDIATION", copy, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ExecutionImageRemovesAptOnlyAfterInstallingItsToolchain()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var runtime = dockerfile.Split(" AS exec-runtime", StringSplitOptions.None)[1]
            .Split("\nFROM ", StringSplitOptions.None)[0];
        var removal = runtime.IndexOf("RUN apt-get purge -y --allow-remove-essential apt", StringComparison.Ordinal);
        Assert.True(removal > runtime.IndexOf("playwright install-deps chromium", StringComparison.Ordinal));
        Assert.DoesNotContain("apt-get install", runtime[removal..], StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get update", runtime[removal..], StringComparison.Ordinal);
        Assert.Contains("for tool in apt apt-get apt-cache apt-config apt-mark apt-key", runtime, StringComparison.Ordinal);
        Assert.Contains("&& dpkg --audit", runtime, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get autoremove", runtime, StringComparison.Ordinal);
    }

    [Fact]
    public void KubernetesServerUsesDedicatedEmbeddingEndpointAndIdentity()
    {
        var yaml = Home("Deployment", "harness-server");

        Assert.Matches(@"(?s)name: Embeddings__BaseUrl\s+value: http://192\.168\.1\.250:18081/", yaml);
        Assert.Matches(@"(?s)name: Embeddings__Model\s+value: embeddinggemma2", yaml);
        Assert.Matches(@"(?s)name: Embeddings__Dimensions\s+value: \""768\""", yaml);
    }

    // Dreaming's local days follow the node's zone. The image's /etc/localtime is a symlink to UTC: a
    // mount over it lands on the zoneinfo file and .NET still reports UTC, so TZ names a separate mount.
    [Fact]
    public void KubernetesServerFollowsTheNodeTimeZone()
    {
        var yaml = File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes/base/server.yaml"));
        var server = yaml[yaml.IndexOf("        - name: server\n", StringComparison.Ordinal)..];

        Assert.Matches(@"name: TZ\s+value: /etc/harness/localtime\n", server);
        Assert.Matches(@"name: node-localtime\s+mountPath: /etc/harness/localtime\s+readOnly: true", server);
        Assert.Matches(@"name: node-localtime\s+hostPath:\s+path: /etc/localtime\s+type: File\n", server);
        Assert.DoesNotContain("mountPath: /etc/localtime", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeMountsReadOnlyIdempotentVectorBootstrap()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var init = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/compose/postgres-init/001-vector.sql"));

        Assert.Contains(
            "./deploy/compose/postgres-init/001-vector.sql:/docker-entrypoint-initdb.d/001-vector.sql:ro",
            compose,
            StringComparison.Ordinal);
        Assert.Matches(
            new Regex(@"^\s*CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+vector\s+WITH\s+SCHEMA\s+public\s*;\s*$",
                RegexOptions.IgnoreCase | RegexOptions.Multiline),
            init);
    }

    // Docker gives a container 64 MB. Connections that ran a query in parallel keep some of it, so a server with many busy
    // ones was refused queries ("could not resize shared memory segment").
    [Fact]
    public void EveryShippedPostgreSqlHasSharedMemoryForAFullConnectionPool()
    {
        Assert.Matches(@"(?m)^    shm_size: 256m$", File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml")));
        Assert.Matches(@"- name: shm\s+emptyDir:\s+medium: Memory\s+sizeLimit: 256Mi", Deploy("kubernetes/components/single-node/postgres.yaml"));
    }

    [Fact]
    public void ExecutionRuntimeProvidesPortableEnvironmentAndGeneralPurposeTools()
    {
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var template = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Execution/OwnerPodTemplate.cs"));

        // Owner Pods take these from the image; a Pod sets only its identity and scratch location.
        Assert.Contains("ENV HARNESS_EXEC_LOCALE=en_US.UTF-8", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ENV HARNESS_EXEC_TIME_ZONE=America/Phoenix", dockerfile, StringComparison.Ordinal);
        Assert.Contains("Memory(\"exec-shm\", \"1Gi\")", template, StringComparison.Ordinal);
        // The probe needs no token: anything bearing one on argv would be readable through /proc.
        Assert.Contains("http://runtime/healthz", template, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", template, StringComparison.Ordinal);

        foreach (var package in new[]
                 {
                     "ccache", "cmake", "ffmpeg", "fzf", "gdb", "gdbserver", "gh", "git-lfs", "jq",
                     "ripgrep", "sqlite3", "strace", "tmux", "unzip", "valgrind", "wget", "xxd"
                 })
            Assert.Matches($@"(?m)^\s+{Regex.Escape(package)}\s*\\?$", dockerfile);
    }

    [Fact]
    public void ExecutionRuntimeProvidesBoundedMemoryBackedTemporaryFiles()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var template = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Execution/OwnerPodTemplate.cs"));
        var launcher = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.ExecLauncher/launcher.c"));

        Assert.Contains("/tmp:size=1073741824,mode=1777", compose, StringComparison.Ordinal);
        Assert.Contains("Memory(\"exec-tmp\", \"1Gi\")", template, StringComparison.Ordinal);
        Assert.Contains("new { name = \"exec-tmp\", mountPath = \"/tmp\" }", template, StringComparison.Ordinal);
        Assert.Matches("(?s)name = \"exec\".*?requests = new \\{ cpu = \"50m\", memory = ExecutionMemoryRequest \\},\\s*limits = new \\{ cpu = \"4\", memory = ExecutionMemoryLimit \\}", template);
        // The admission policy pins the same limits.
        Assert.Equal(("2Gi", "5Gi"), (OwnerPodTemplate.ExecutionMemoryRequest, OwnerPodTemplate.ExecutionMemoryLimit));
        var policy = File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes/base/execution.yaml"));
        Assert.Contains("execContainer[0].resources.limits['cpu'] == '4'", policy, StringComparison.Ordinal);
        Assert.Contains("limits['memory'] == '5Gi'", policy, StringComparison.Ordinal);
        Assert.Contains("requests['memory'] == '2Gi'", policy, StringComparison.Ordinal);
        Assert.Contains(
            "const char *writable_temporary[] = { \"/tmp\", \"/dev/shm\" };",
            launcher,
            StringComparison.Ordinal);
        Assert.Contains("~(LANDLOCK_ACCESS_FS_EXECUTE", launcher, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutionRuntimeIncludesPinnedPlaywrightBrowserAutomation()
    {
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var packageJson = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.BrowserRuntime/package.json"));
        var packageLock = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.BrowserRuntime/package-lock.json"));
        var launcher = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.BrowserRuntime/playwright-cli"));
        var sandboxLauncher = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.ExecLauncher/launcher.c"));
        // The launcher includes the Playwright owner, which execs the pinned CLI.
        var playwrightOwner = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.ExecLauncher/playwright-owner.h"));
        using var package = JsonDocument.Parse(packageJson);
        using var locked = JsonDocument.Parse(packageLock);

        Assert.Equal("0.1.27", package.RootElement.GetProperty("dependencies")
            .GetProperty("@playwright/cli").GetString());
        Assert.Equal("0.1.27", locked.RootElement.GetProperty("packages")
            .GetProperty("node_modules/@playwright/cli").GetProperty("version").GetString());
        Assert.Equal("1.67.0-alpha-2026-12-17", locked.RootElement.GetProperty("packages")
            .GetProperty("node_modules/playwright-core").GetProperty("version").GetString());
        Assert.Contains("FROM node:24.24.0-bookworm-slim AS browser-tools", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("npm ci --ignore-scripts --omit=dev", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("playwright install --no-shell chromium", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("playwright install-deps chromium", dockerfile, StringComparison.Ordinal);
        Assert.Contains("PLAYWRIGHT_BROWSERS_PATH=/opt/harness-browser/browsers", launcher,
            StringComparison.Ordinal);
        Assert.Contains("NO_UPDATE_NOTIFIER=1", launcher, StringComparison.Ordinal);
        Assert.Contains("PLAYWRIGHT_MCP_BROWSER:-chromium", launcher, StringComparison.Ordinal);
        Assert.Contains("PLAYWRIGHT_MCP_SANDBOX:-false", launcher, StringComparison.Ordinal);
        Assert.Contains("mkdir -p \"$harness_workspace/.playwright\"", launcher,
            StringComparison.Ordinal);
        Assert.Contains("#define PLAYWRIGHT_EXECUTABLE \"/usr/local/bin/playwright-cli\"",
            sandboxLauncher, StringComparison.Ordinal);
        Assert.Contains("#include \"playwright-owner.h\"", sandboxLauncher, StringComparison.Ordinal);
        Assert.Contains("execv(PLAYWRIGHT_EXECUTABLE, arguments)", playwrightOwner,
            StringComparison.Ordinal);
        Assert.Equal("playwright_page", PlaywrightPageTool.ToolDefinition.Name);
    }

    [Fact]
    public void KubernetesPersistentStorageHasUniformDeploymentProvenance()
    {
        var yaml = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/sites/home/workspace-storage.yaml"));
        var resources = yaml.Split("---", StringSplitOptions.TrimEntries);

        Assert.Equal(8, resources.Length);
        // Native homes are per owner, provisioned beneath /srv/harness/native (server.yaml's native-state mount).
        var expectedVolumes = new[]
        {
            "harness-workspaces", "harness-channel-state", "harness-web-search-state", "harness-tools"
        };
        var expectedResources = expectedVolumes.SelectMany(name => new[]
        {
            $"PersistentVolume:{name}", $"PersistentVolumeClaim:{name}"
        }).Order(StringComparer.Ordinal).ToArray();
        var actualResources = resources.Select(resource =>
            Regex.Match(resource, @"(?m)^kind: (?<kind>PersistentVolume(?:Claim)?)$")
                .Groups["kind"].Value + ":" +
            Regex.Match(resource, @"(?m)^  name: (?<name>[a-z0-9-]+)$")
                .Groups["name"].Value).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedResources, actualResources);
        var versions = resources.Select(resource => Regex.Match(
            resource, "app\\.kubernetes\\.io/version: \\\"(?<value>[0-9a-f]{7})\\\""));
        var commits = resources.Select(resource => Regex.Match(
            resource, "harness\\.openclaw\\.dev/source-commit: (?<value>[0-9a-f]{40})"));

        Assert.All(versions, match => Assert.True(match.Success));
        Assert.All(commits, match => Assert.True(match.Success));
        Assert.Single(versions.Select(match => match.Groups["value"].Value).Distinct());
        Assert.Single(commits.Select(match => match.Groups["value"].Value).Distinct());
    }

    [Fact]
    public void ManagedHttpsUsesCertManagerWithServerOnlyLeastPrivilegeCredentials()
    {
        var deployment = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/base/server.yaml"));
        var rbac = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/base/tls-automation-rbac.yaml"));
        var kustomization = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/base/kustomization.yaml"));

        Assert.Contains("serviceAccountName: harness-server", deployment, StringComparison.Ordinal);
        Assert.Contains("automountServiceAccountToken: false", deployment, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(
            deployment,
            "mountPath: /var/run/secrets/harness-kubernetes"));
        Assert.Single(Regex.Matches(deployment, "mountPath: /var/run/harness-ca"));
        Assert.Matches(
            @"(?s)name: harness-public-ca\s+secret:\s+secretName: harness-local-ca\s+optional: true\s+items:\s+- key: tls\.crt\s+path: ca\.crt",
            deployment);
        Assert.Contains("HttpsAutomation__Enabled", deployment, StringComparison.Ordinal);
        Assert.Contains("tls-automation-rbac.yaml", kustomization, StringComparison.Ordinal);
        Assert.Contains("resourceNames:", rbac, StringComparison.Ordinal);
        Assert.Contains("- harness-selfsigned-bootstrap", rbac, StringComparison.Ordinal);
        Assert.Contains("- harness-local-ca", rbac, StringComparison.Ordinal);
        Assert.Contains("- harness-tls", rbac, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets", rbac, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(RepositoryRoot, "deploy/kubernetes/base/ingress.yaml")));
    }

    [Fact]
    public void CloakRuntimeIsPinnedAndUsesDedicatedPersistentSecretState()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var kubernetes = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/base/server.yaml"));
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var package = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.CloakAdapter/package.json"));

        Assert.Contains("FROM node:24.24.0-bookworm-slim AS cloak-adapter", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("\"@cloak-software/bot-sdk\": \"0.7.1\"", package,
            StringComparison.Ordinal);
        Assert.Contains("npm ci --ignore-scripts", dockerfile, StringComparison.Ordinal);
        Assert.Contains("voice-engine.mjs", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("patch-package", package, StringComparison.Ordinal);
        // Scores depend on these exact files: the image pins them and fails its build on drift.
        var worker = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.CloakAdapter/voice-turn-worker.mjs"));
        foreach (Match pin in Regex.Matches(worker, @"sha256: '([0-9a-f]{64})'"))
            Assert.Contains("--checksum=sha256:" + pin.Groups[1].Value, dockerfile, StringComparison.Ordinal);
        Assert.Contains("node voice-turn-selftest.mjs", dockerfile, StringComparison.Ordinal);
        Assert.Matches(@"(?s)name: Channels__Cloak__VoiceTurnDetection\s+value: (live|shadow|off)", kubernetes);
        Assert.Contains("channel-data:/var/lib/harness/channels", compose,
            StringComparison.Ordinal);
        Assert.Contains("Channels__Cloak__StatePath: /var/lib/harness/channels/cloak",
            compose, StringComparison.Ordinal);
        Assert.Matches(
            @"(?s)name: channel-state\s+mountPath: /var/lib/harness/channels",
            kubernetes);
    }

    [Fact]
    public void TheCloakAdapterShipsOnlyFromItsOwnStage()
    {
        // The image's /app/CloakAdapter comes from the cloak-adapter stage. A server-build copy made every
        // adapter edit rerun the .NET publish (about 70 s) and put dead modules in exec-runtime and native-worker.
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var project = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Harness.Server.csproj"));
        var serverBuild = dockerfile[..dockerfile.IndexOf(" AS bash-parser", StringComparison.Ordinal)];

        Assert.DoesNotContain("Harness.CloakAdapter", serverBuild, StringComparison.Ordinal);
        Assert.DoesNotContain("Harness.CloakAdapter", project, StringComparison.Ordinal);
        Assert.Contains("COPY --from=cloak-adapter /cloak /app/CloakAdapter", dockerfile, StringComparison.Ordinal);
        Assert.Matches(@"COPY src/Harness\.CloakAdapter/package\.json src/Harness\.CloakAdapter/package-lock\.json \./\nRUN npm ci ", dockerfile);
        var modules = Directory.GetFiles(Path.Combine(RepositoryRoot, "src/Harness.CloakAdapter"), "*.mjs")
            .Select(path => Path.GetFileName(path)).Where(name => !name.EndsWith(".test.mjs", StringComparison.Ordinal));
        foreach (var module in modules)
            Assert.Contains($"COPY src/Harness.CloakAdapter/{module} ./{module}", dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public void CloakPackagePinsMatchTheLockfileAndTheVoiceEngineGuard()
    {
        string Read(string file) => File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.CloakAdapter", file));
        using var package = JsonDocument.Parse(Read("package.json"));
        using var locked = JsonDocument.Parse(Read("package-lock.json"));
        var engine = Read("voice-engine.mjs");
        var packages = locked.RootElement.GetProperty("packages");
        var pins = package.RootElement.GetProperty("dependencies").EnumerateObject()
            .Select(pin => (pin.Name, Version: pin.Value.GetString()!)).ToArray();
        string Guard(string name) => Assert.Single(Regex.Matches(
            engine, $@"(?m)^const {name} = '([^']+)'$")).Groups[1].Value;

        Assert.Equal(pins, packages.GetProperty("").GetProperty("dependencies").EnumerateObject()
            .Select(pin => (pin.Name, Version: pin.Value.GetString()!)));
        foreach (var (name, version) in pins)
        {
            Assert.Matches(@"^\d+\.\d+\.\d+$", version);
            Assert.Equal(version, packages.GetProperty("node_modules/" + name)
                .GetProperty("version").GetString());
        }
        // voice-engine.mjs resolvePinnedRtc guards the exact vendor layouts that the
        // voice engine and media capture reach into.
        var rtc = Guard("RTC_VERSION");
        var ffi = Guard("FFI_VERSION");
        Assert.Contains(("@livekit/rtc-node", rtc), pins);
        Assert.Contains(("@livekit/rtc-ffi-bindings", ffi), pins);
        // rtc-node requires exactly this FFI build; independent FFI releases do not mix.
        Assert.Equal(ffi, packages.GetProperty("node_modules/@livekit/rtc-node")
            .GetProperty("dependencies").GetProperty("@livekit/rtc-ffi-bindings").GetString());
    }

    [Fact]
    public void NativeProviderImagePinsMatchTheAdmittedVersions()
    {
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));
        string Argument(string name) => Assert.Single(Regex.Matches(
            dockerfile, $@"(?m)^ARG {name}=(\S+)$")).Groups[1].Value;

        // The image build checks each binary's --version output in these exact forms.
        Assert.Contains("--version)\" = \"codex-cli ${CODEX_VERSION}\"", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("--version)\" = \"${CLAUDE_CODE_VERSION} (Claude Code)\"", dockerfile,
            StringComparison.Ordinal);
        Assert.Equal(CodexSettings.DefaultRequiredVersion, "codex-cli " + Argument("CODEX_VERSION"));
        Assert.Equal(ClaudeCodeSettings.NativeVersion, Argument("CLAUDE_CODE_VERSION"));
        Assert.Equal(ClaudeCodeSettings.NativeVersion + " (Claude Code)",
            ClaudeCodeSettings.DefaultRequiredVersion);
    }

    // Agent commands run in owner Pods, so the server image installs only what the server process itself runs: bash for
    // the permission initializer, ffmpeg/ffprobe for video media, git for upstream fetch and push, GSSAPI for Npgsql,
    // and Python for the bundled ESPHome voice bridge.
    [Fact]
    public void TheServerImageInstallsOnlyWhatTheServerRuns()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var server = dockerfile.Split(" AS final", StringSplitOptions.None)[1];
        var install = Regex.Match(server, @"apt-get install -y --no-install-recommends \\(?<packages>(?:\s+[a-z0-9.+-]+ \\)+)");
        Assert.True(install.Success);
        var packages = install.Groups["packages"].Value.Split([' ', '\\', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["bash", "ffmpeg", "git", "libgssapi-krb5-2", "python3"], packages);
    }

    // Spec 9.2.2: every native launch is in an owner's Pod. The server image has no CLI to launch and the deployments
    // give it no home to launch one in, so this cannot quietly come back as a fallback.
    [Fact]
    public void TheServerImageAndDeploymentsHaveNoNativeProviderProcessOrState()
    {
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var server = dockerfile.Split(" AS final", StringSplitOptions.None)[1];
        foreach (var gone in new[] { "/usr/local/bin/codex", "/usr/local/bin/claude", "CODEX_HOME", "var/lib/harness/codex", "var/lib/harness/claude" })
            Assert.DoesNotContain(gone, server, StringComparison.Ordinal);
        foreach (var file in new[] { "compose.yaml", "deploy/kubernetes/base/server.yaml", "deploy/kubernetes/sites/home/workspace-storage.yaml" })
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot, file));
            foreach (var gone in new[] { "CODEX_HOME", "Codex__", "ClaudeCode__", "codex-home", "claude-home", "codex-data", "claude-data", "/srv/harness/codex", "/srv/harness/claude" })
                Assert.DoesNotContain(gone, text, StringComparison.Ordinal);
        }
        var worker = dockerfile.Split(" AS native-worker", StringSplitOptions.None)[1].Split("\nFROM ", StringSplitOptions.None)[0];
        foreach (var gone in new[] { "/opt/harness-tools", "/workspaces", "harness-exec-launcher", "libharness_bash", "yt-dlp" })
            Assert.DoesNotContain(gone, worker, StringComparison.Ordinal);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void RemoteProjectStorageConfinesPrivilegeToTheHelperAndPropagatesMountsToBothContainers()
    {
        string Read(string file) => File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes", file));
        var server = Read("base/server.yaml");
        var helper = Read("base/storage-helper.yaml");
        var workerStorage = Read("sites/home/worker-storage.yaml");
        var kustomization = Read("base/kustomization.yaml");
        var homeKustomization = Read("sites/home/kustomization.yaml");
        var renderedServer = Home("Deployment", "harness-server");
        var renderedHelper = Home("DaemonSet", "harness-storage-helper");
        string Section(string start, string end) => server[server.IndexOf(start, StringComparison.Ordinal)..server.IndexOf(end, StringComparison.Ordinal)];
        var init = Section("- name: initialize-workspace-permissions", "      containers:");
        var core = Section("        - name: server\n", "      securityContext:\n        fsGroup");
        var execution = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Execution/OwnerPodTemplate.cs"));

        // New shares beneath users/<owner>/projects/<id> reach the server and that owner's Pod without a restart.
        Assert.Matches(@"name: workspaces\s+mountPath: /var/lib/harness/workspaces\s+mountPropagation: HostToContainer", core);
        Assert.Contains("mountPath = \"/workspaces\", mountPropagation = \"HostToContainer\"", execution, StringComparison.Ordinal);
        Assert.DoesNotContain("mountPropagation", init, StringComparison.Ordinal);
        Assert.DoesNotContain("Bidirectional", server, StringComparison.Ordinal);
        Assert.DoesNotContain("privileged", server, StringComparison.Ordinal);

        // Helper control socket and SMB credentials are server-only, never in execution.
        Assert.Matches(@"name: storage-helper-control\s+mountPath: /run/harness-storage\s+readOnly: true", core);
        Assert.Contains("name: storage-credentials", core, StringComparison.Ordinal);
        Assert.Contains("chmod 0700 /var/lib/harness/storage-credentials", init, StringComparison.Ordinal);
        Assert.DoesNotContain("storage-helper-control", execution, StringComparison.Ordinal);
        Assert.DoesNotContain("storage-credentials", execution, StringComparison.Ordinal);
        Assert.Matches(@"name: storage-helper-control\s+hostPath:\s+path: /run/harness-storage\s+type: DirectoryOrCreate", server);
        Assert.Contains("ProjectStorage__CredentialPath", core, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^ +claimName: harness-storage-credentials-wk-01$", renderedServer);
        Assert.Contains("path: /srv/harness/storage-credentials", workerStorage, StringComparison.Ordinal);

        // The helper is the only privileged component: its own namespace, host network (mounts
        // outlive helper restarts), the workspace hostPath with Bidirectional propagation, no API
        // token and no Service or listener.
        Assert.Contains("pod-security.kubernetes.io/enforce: privileged", helper, StringComparison.Ordinal);
        Assert.Contains("namespace: harness-storage", helper, StringComparison.Ordinal);
        Assert.Contains("kind: DaemonSet", helper, StringComparison.Ordinal);
        Assert.DoesNotContain("kind: Service\n", helper, StringComparison.Ordinal);
        Assert.DoesNotContain("containerPort", helper, StringComparison.Ordinal);
        Assert.DoesNotContain("RoleBinding", helper, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(helper, "automountServiceAccountToken: false").Count);
        Assert.Contains("kubernetes.io/hostname: k8s-wk-01", renderedHelper, StringComparison.Ordinal);
        Assert.Contains("hostNetwork: true", helper, StringComparison.Ordinal);
        Assert.Contains("privileged: true", helper, StringComparison.Ordinal);
        Assert.Contains("readOnlyRootFilesystem: true", helper, StringComparison.Ordinal);
        Assert.Matches(@"name: workspaces\s+mountPath: /srv/harness/workspaces\s+mountPropagation: Bidirectional", helper);
        Assert.Matches(@"name: workspaces\s+hostPath:\s+path: \S+\s+type: Directory\n", helper);
        Assert.Matches(@"hostPath:\s+path: /srv/harness/workspaces\s+type: Directory\s+name: workspaces\n", renderedHelper);
        Assert.Matches(@"hostPath:\s+path: /srv/harness/workspaces\s+type: Directory\n", Home("PersistentVolume", "harness-workspaces-wk-01"));
        Assert.Matches(@"name: credentials\s+emptyDir:\s+medium: Memory", helper);
        Assert.Matches(@"image: (ghcr\.io/kklouzal/)?harness-storage-helper:[0-9a-f]{12}\n", renderedHelper);
        Assert.Contains("- storage-helper.yaml", kustomization, StringComparison.Ordinal);
        Assert.Contains("- storage-credentials.yaml", homeKustomization, StringComparison.Ordinal);
        Assert.Contains("- worker-storage.yaml", homeKustomization, StringComparison.Ordinal);

        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.StorageHelper/Dockerfile"));
        Assert.Contains("nfs-common cifs-utils", dockerfile, StringComparison.Ordinal);
        Assert.Contains("harness-record-container-packages apt", dockerfile, StringComparison.Ordinal);

        // The image is the one source of the helper's paths (scripts/test-storage-helper runs it with no environment): the manifest
        // restates none of them, and the image's paths are where the manifest mounts the workspace, control and credential directories.
        foreach (var restated in new[] { "HARNESS_STORAGE_WORKSPACE_ROOT", "HARNESS_STORAGE_SOCKET", "HARNESS_STORAGE_TOKEN",
                     "HARNESS_STORAGE_CREDENTIAL_DIRECTORY", "DOTNET_EnableDiagnostics" })
            Assert.DoesNotContain(restated, helper, StringComparison.Ordinal);
        Assert.Contains("HARNESS_STORAGE_WORKSPACE_ROOT=/srv/harness/workspaces", dockerfile, StringComparison.Ordinal);
        Assert.Contains("DOTNET_EnableDiagnostics=0", dockerfile, StringComparison.Ordinal);
        Assert.Equal("/run/harness-storage", Path.GetDirectoryName(global::Harness.Storage.StorageHelperProtocol.DefaultSocketPath));
        Assert.Equal("/run/harness-storage", Path.GetDirectoryName(global::Harness.Storage.StorageHelperProtocol.DefaultTokenPath));
        Assert.Matches(@"name: control\s+mountPath: /run/harness-storage\n", helper);
        Assert.Matches($@"name: credentials\s+mountPath: {Regex.Escape(global::Harness.StorageHelper.StorageHelperHost.DefaultCredentialDirectory)}\n", helper);
    }

    [Fact]
    public void UpstreamCredentialKeyIsAnOptionalServerOnlyReadOnlySecret()
    {
        var kubernetes = File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes/base/server.yaml"));
        Assert.Matches(@"(?s)name: Upstream__CredentialKeyPath\s+value: /var/lib/harness/upstream-key/credential-key", kubernetes);
        Assert.Matches(@"(?s)- name: upstream-credential-key\s+secret:\s+secretName: harness-upstream-credential-key\s+optional: true\s+defaultMode: 288", kubernetes);
        // Mounted once, read-only, and only in the server container (never the execution sidecar).
        var mounts = Regex.Matches(kubernetes, @"- name: upstream-credential-key\s+mountPath: (?<path>\S+)\s+readOnly: true");
        Assert.Equal("/var/lib/harness/upstream-key", Assert.Single(mounts).Groups["path"].Value);
        Assert.DoesNotContain("upstream-credential-key", File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Execution/OwnerPodTemplate.cs")),
            StringComparison.Ordinal);
    }

    // Milestone 4: one on-demand Pod per owner replaces the sidecar. Server, admission and storage must agree.
    // Spec 19.2, 24.1: no configured identity is left to deploy, and Compose sets the origin that sessions require.
    [Fact]
    public void NoDeploymentConfiguresATrustedLanIdentity()
    {
        foreach (var file in new[] { "deploy/kubernetes/base/server.yaml", "compose.yaml" })
        {
            var text = File.ReadAllText(Path.Combine(RepositoryRoot, file));
            Assert.DoesNotContain("TrustedLan", text, StringComparison.Ordinal);
            Assert.DoesNotContain("harness-identity", text, StringComparison.Ordinal);
            Assert.Contains("Accounts__PublicOrigin", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OwnerPodsReplaceTheSidecarAndEveryManifestAgrees()
    {
        var server = Deploy("kubernetes/base/server.yaml");
        var execution = Deploy("kubernetes/base/execution.yaml");
        var renderedServer = Home("Deployment", "harness-server");
        var renderedPolicy = Home("ValidatingAdmissionPolicy", "harness-owner-pods");
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Dockerfile"));
        string Value(string name) => EnvironmentValue(renderedServer, name);

        Assert.DoesNotContain("name: exec-runtime", server, StringComparison.Ordinal);
        Assert.DoesNotContain("exec-control", server, StringComparison.Ordinal);
        Assert.DoesNotContain("execution-temporary-files", server, StringComparison.Ordinal);
        Assert.DoesNotContain("execution-shared-memory", server, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecutionRuntime__", server, StringComparison.Ordinal);
        Assert.DoesNotContain("IMAGE_TAG", execution, StringComparison.Ordinal);
        Assert.DoesNotContain("STORAGE_NODE", execution, StringComparison.Ordinal);
        Assert.Contains("- execution.yaml", Deploy("kubernetes/base/kustomization.yaml"), StringComparison.Ordinal);

        // The image pair the server is told to run is exactly what the admission policy pins (one site.env entry each).
        Assert.Matches(@"^(ghcr\.io/kklouzal/)?harness-exec-runtime:[0-9a-f]{12}$", Value("Execution__ExecutionImage"));
        Assert.Matches(@"^(ghcr\.io/kklouzal/)?harness-native-worker:[0-9a-f]{12}$", Value("Execution__NativeImage"));
        Assert.Equal(Value("Execution__ExecutionImage"), PolicyVariable(renderedPolicy, "execImage"));
        Assert.Equal(Value("Execution__NativeImage"), PolicyVariable(renderedPolicy, "nativeImage"));
        Assert.Contains("variables.nativeContainer[0].image == variables.nativeImage", execution, StringComparison.Ordinal);
        Assert.Contains("variables.execContainer[0].image == variables.execImage", execution, StringComparison.Ordinal);
        Assert.Equal("harness-execution", Value("Execution__Namespace"));
        var node = Value("Execution__Node");
        Assert.Equal(node, PolicyVariable(renderedPolicy, "storageNode"));
        Assert.Contains("object.spec.nodeSelector['kubernetes.io/hostname'] == variables.storageNode", execution, StringComparison.Ordinal);
        Assert.Contains($"kubernetes.io/hostname: {node}", Home("DaemonSet", "harness-storage-helper"), StringComparison.Ordinal);
        foreach (var file in new[] { "kubernetes/sites/home/workspace-storage.yaml", "kubernetes/sites/home/storage-credentials.yaml" })
        {
            var retainedStorage = Deploy(file);
            Assert.DoesNotContain("DirectoryOrCreate", retainedStorage, StringComparison.Ordinal);
            Assert.DoesNotContain("k8s-cp-01", retainedStorage, StringComparison.Ordinal);
            Assert.Contains("- k8s-cp-03", retainedStorage, StringComparison.Ordinal);
        }
        Assert.Equal(10, Deploy("kubernetes/sites/home/worker-storage.yaml").Split("\n---\n", StringSplitOptions.TrimEntries).Length);
        var claims = Regex.Matches(renderedServer, @"(?m)^ +claimName: ([a-z0-9-]+)$");
        Assert.Equal(5, claims.Count);
        foreach (Match match in claims)
        {
            var claim = match.Groups[1].Value;
            Assert.EndsWith("-wk-01", claim, StringComparison.Ordinal);
            var volume = Home("PersistentVolume", claim);
            var claimResource = Home("PersistentVolumeClaim", claim);
            Assert.Contains($"- {node}", volume, StringComparison.Ordinal);
            Assert.Contains("type: Directory\n", volume, StringComparison.Ordinal);
            Assert.Contains("persistentVolumeReclaimPolicy: Retain", volume, StringComparison.Ordinal);
            Assert.Contains($"volumeName: {claim}", claimResource, StringComparison.Ordinal);
        }
        // The admission policy names the same host paths the server is told to use.
        Assert.Equal(Value("Execution__HostWorkspaceRoot"), PolicyVariable(renderedPolicy, "hostWorkspaceRoot"));
        Assert.Equal(Value("Execution__HostToolsRoot"), PolicyVariable(renderedPolicy, "hostToolsRoot"));
        Assert.Equal(Value("Execution__HostNativeRoot"), PolicyVariable(renderedPolicy, "hostNativeRoot"));
        Assert.Contains("variables.hostWorkspaceRoot + '/users/' + variables.owner", execution, StringComparison.Ordinal);
        Assert.Contains("'tools': variables.hostToolsRoot", execution, StringComparison.Ordinal);
        Assert.Contains("variables.hostNativeRoot + '/' + variables.owner", execution, StringComparison.Ordinal);
        Assert.Contains($"'{Value("Execution__HostControlRoot")}/' + variables.owner", execution, StringComparison.Ordinal);
        Assert.Matches($@"hostPath:\s+path: {Regex.Escape(Value("Execution__HostNativeRoot"))}\s+type: Directory\s+name: native-state\n", renderedServer);

        // The schema has its own credentials; the serving role cannot change it.
        var migrate = server[server.IndexOf("- name: migrate-schema", StringComparison.Ordinal)..server.IndexOf("- name: initialize-workspace-permissions", StringComparison.Ordinal)];
        Assert.Contains("- --migrate", migrate, StringComparison.Ordinal);
        Assert.Contains("name: harness-postgres-migration", migrate, StringComparison.Ordinal);
        Assert.Contains("name: ConnectionStrings__PostgresMigration", migrate, StringComparison.Ordinal);
        Assert.Contains("name: Database__RuntimeRole", migrate, StringComparison.Ordinal);
        Assert.DoesNotContain("harness-postgres-client", server, StringComparison.Ordinal);
        var core = server[server.IndexOf("        - name: server\n", StringComparison.Ordinal)..];
        Assert.Contains("name: harness-postgres-runtime", core, StringComparison.Ordinal);
        Assert.DoesNotContain("harness-postgres-migration", core, StringComparison.Ordinal);
        Assert.StartsWith("https://", Value("Accounts__PublicOrigin"), StringComparison.Ordinal);

        // A small worker stage, and the server image stays the file's default target.
        var worker = dockerfile.Split(" AS native-worker", StringSplitOptions.None)[1].Split("\nFROM ", StringSplitOptions.None)[0];
        Assert.Contains("--harness-native-worker", worker, StringComparison.Ordinal);
        // AC43: code sharing either container cannot reach its PID 1 through the runtime's diagnostics socket.
        Assert.Contains("ENV DOTNET_EnableDiagnostics=0", worker, StringComparison.Ordinal);
        Assert.Contains("ENV DOTNET_EnableDiagnostics=0", dockerfile.Split(" AS exec-runtime", StringSplitOptions.None)[1].Split("\nFROM ", StringSplitOptions.None)[0], StringComparison.Ordinal);
        Assert.Contains("COPY --from=codex /usr/local/bin/codex ", worker, StringComparison.Ordinal);
        Assert.Contains("COPY --from=claude-code /usr/local/bin/claude ", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("cloak", worker, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("AS final", Regex.Matches(dockerfile, @"(?m)^FROM .+$")[^1].Value.TrimEnd(), StringComparison.Ordinal);

        // Compose has no shared executor left behind the login screen (spec 14.4).
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        foreach (var gone in new[] { "exec-runtime", "exec-init", "exec-control", "ExecutionRuntime__", "Execution__" })
            Assert.DoesNotContain(gone, compose, StringComparison.Ordinal);

        // AC49: no quota is claimed, so PV capacity cannot be taken for one.
        Assert.Contains("not a quota", File.ReadAllText(Path.Combine(RepositoryRoot, "docs/execution.md")), StringComparison.Ordinal);
    }

    private static string Deploy(string file) => File.ReadAllText(Path.Combine(RepositoryRoot, "deploy", file));

    // The home site as `kubectl apply -k deploy/kubernetes/sites/home` applies it: the base with the site's values,
    // storage and network specifics. Kustomize sorts each object's keys. Site values are asserted here, structure in the base.
    private static readonly Lazy<string> RenderedHomeSite = new(() =>
    {
        var info = new ProcessStartInfo("kubectl") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("kustomize");
        info.ArgumentList.Add(Path.Combine(RepositoryRoot, "deploy/kubernetes/sites/home"));
        using var process = Process.Start(info)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var rendered = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? rendered : throw new InvalidOperationException($"kubectl kustomize failed: {stderr.Result}");
    });

    private static string Home(string kind, string name) => Kind(RenderedHomeSite.Value, kind, name);

    private static string EnvironmentValue(string workload, string name) =>
        Assert.Single(Regex.Matches(workload, $@"(?m)^\s+- name: {Regex.Escape(name)}\r?\n\s+value: (.+)$")).Groups[1].Value.TrimEnd();

    // A site value the owner-Pod admission policy holds as a variable whose expression is one quoted string literal.
    private static string PolicyVariable(string policy, string name) =>
        Assert.Single(Regex.Matches(policy, $@"(?m)^  - expression: '''(?<value>[^']+)'''\n    name: {Regex.Escape(name)}$")).Groups["value"].Value;

    private static string[] Documents(string yaml) => Regex.Split(yaml, @"(?m)^---\s*$");

    private static string Kind(string yaml, string kind, string name) => Assert.Single(Documents(yaml), document =>
        Regex.IsMatch(document, $@"(?m)^kind: {Regex.Escape(kind)}\s*$") && Regex.IsMatch(document, $@"(?m)^  name: {Regex.Escape(name)}\s*$"));

    // The boundary of companion specification sections 5.2 and 8.2, locked in.
    [Fact]
    public void TheCompanionProxyHoldsOnlyItsOwnKeyAndNeverTheOwnerKey()
    {
        var proxy = Deploy("kubernetes/base/companion-proxy.yaml");
        var deployment = Kind(proxy, "Deployment", "harness-companion-proxy");
        Assert.Contains("name: harness-companion-proxy-key", deployment, StringComparison.Ordinal);
        Assert.DoesNotContain("harness-proxy-key", deployment, StringComparison.Ordinal);
        Assert.DoesNotContain("name: HARNESS_PROXY_KEY\n", deployment, StringComparison.Ordinal);
        Assert.Contains("automountServiceAccountToken: false", deployment, StringComparison.Ordinal);
        Assert.Matches(@"(?s)name: companion-tls\s+secret:\s+secretName: harness-companion-tls\s+optional: true", deployment);
        Assert.Matches(@"(?s)name: trust-bundle\s+configMap:\s+name: harness-trust-bundle\s+optional: true", deployment);
        Assert.Matches(@"(?s)name: nginx-run\s+emptyDir:\s+medium: Memory", deployment);
        Assert.Contains("readOnlyRootFilesystem: true", deployment, StringComparison.Ordinal);
        // The web image, running its own configuration.
        var web = Deploy("kubernetes/base/web.yaml");
        Assert.Contains("image: harness-web:", deployment, StringComparison.Ordinal);
        Assert.Matches(@"image: (ghcr\.io/kklouzal/)?harness-web:[0-9a-f]{12}\n", Home("Deployment", "harness-companion-proxy"));
        Assert.Contains("/etc/nginx/nginx-companion.conf", deployment, StringComparison.Ordinal);
        // Readiness is the plain health port and never depends on the watcher or the server.
        Assert.Matches(@"(?s)readinessProbe:\s+httpGet:\s+path: /healthz\s+port: health", deployment);
        Assert.DoesNotContain("exec:", deployment, StringComparison.Ordinal);

        var service = Kind(proxy, "Service", "harness-companion-proxy");
        Assert.Matches(@"(?s)port: 443\s+targetPort: https", service);
        // On the home site, its own LoadBalancer address.
        var homeService = Home("Service", "harness-companion-proxy");
        Assert.Contains("type: LoadBalancer", homeService, StringComparison.Ordinal);
        Assert.Contains("io.cilium/lb-ipam-ips: 172.16.8.19", homeService, StringComparison.Ordinal);

        // The web and execution containers never see the companion key; only the server's gate does.
        Assert.DoesNotContain("harness-companion-proxy-key", web, StringComparison.Ordinal);
        var server = Deploy("kubernetes/base/server.yaml");
        var core = server[server.IndexOf("        - name: server\n", StringComparison.Ordinal)..];
        var execution = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Execution/OwnerPodTemplate.cs"));
        Assert.Matches(@"(?s)name: ApiAccess__CompanionProxyKey\s+valueFrom:\s+secretKeyRef:\s+name: harness-companion-proxy-key", core);
        Assert.DoesNotContain("harness-companion-proxy-key", execution, StringComparison.Ordinal);
        Assert.DoesNotContain("companion-tls", server, StringComparison.Ordinal);
        Assert.Equal("172.16.8.18", EnvironmentValue(Home("Deployment", "harness-server"), "ApiAccess__AllowedHosts"));
        Assert.Equal("172.16.8.19", EnvironmentValue(Home("Deployment", "harness-server"), "HttpsAutomation__CompanionExternalAddress"));
    }

    [Fact]
    public void TheServerHasNoSecretAccessAndOnlyPublicCertificatesAreProjected()
    {
        var rbac = Deploy("kubernetes/base/tls-automation-rbac.yaml");
        Assert.DoesNotContain("secrets", rbac, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pods", rbac, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jobs", rbac, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("serviceaccounts", rbac, StringComparison.OrdinalIgnoreCase);
        var server = Deploy("kubernetes/base/server.yaml");
        Assert.Matches(@"(?s)name: harness-public-ca\s+secret:\s+secretName: harness-local-ca\s+optional: true\s+items:\s+- key: tls\.crt\s+path: ca\.crt", server);
        Assert.Matches(@"(?s)name: harness-public-device-ca\s+secret:\s+secretName: harness-device-ca\s+optional: true\s+items:\s+- key: tls\.crt\s+path: ca\.crt", server);
        Assert.DoesNotContain("tls.key", server, StringComparison.Ordinal);
        // Later generations are read-only for the server.
        var role = Kind(Deploy("kubernetes/base/tls-automation-rbac.yaml"), "Role", "harness-tls-automation");
        var patchable = role[..role.IndexOf("Status of later generations", StringComparison.Ordinal)];
        Assert.DoesNotContain("-g2", patchable, StringComparison.Ordinal);
    }

    [Fact]
    public void TheServerAdmissionPolicyPinsEveryKindItCanCreate()
    {
        var policy = Deploy("kubernetes/base/admission-policy.yaml");
        var binding = Kind(policy, "ValidatingAdmissionPolicyBinding", "harness-server-certificates");
        Assert.Matches(@"validationActions:\s+- Deny", binding);
        Assert.Contains("kubernetes.io/metadata.name: harness", binding, StringComparison.Ordinal);
        Assert.Contains("failurePolicy: Fail", policy, StringComparison.Ordinal);
        Assert.Contains("request.userInfo.username == 'system:serviceaccount:harness:harness-server'", policy, StringComparison.Ordinal);
        foreach (var required in new[]
        {
            "^harness-device-issuer(-g[2-9])?$",
            "['digital signature', 'client auth']",
            "duration(object.spec.duration) <= duration('2160h')",
            "!has(object.spec.isCA) || object.spec.isCA == false",
            "['harness-local-ca', 'harness-device-ca', 'harness-tls', 'harness-companion-tls']",
            "'Harness Local CA'",
            "'Harness Device CA'",
            "^harness-local-ca(-g[2-9])?$",
            "!has(object.spec.uris)",
            "!has(object.spec.ipAddresses)",
            "variables.name == 'harness-companion-tls' ? 2 : 1",
            "harness-selfsigned-bootstrap",
            "harness-device-issuer",
            "variables.name == 'harness-trust-bundle'"
        })
            Assert.Contains(required, policy, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRootRotatorHasItsOwnNarrowIdentityAndNothingOfTheServers()
    {
        var rotator = Deploy("kubernetes/base/root-rotator.yaml");
        var role = Kind(rotator, "Role", "harness-root-rotator");
        // Two rules touch Secrets: creating the next root's, which admission pins, and deleting retired generations' keys.
        // It reads no key, of any generation, ever.
        Assert.Equal(2, Regex.Matches(role, @"- secrets\b").Count);
        Assert.Matches(@"(?s)resources:\s+- secrets\s+verbs:\s+- create\s", role);
        Assert.DoesNotMatch(@"(?s)- secrets\s+(resourceNames:\s+(- \S+\s+)+)?verbs:\s+(- \w+\s+)*- (get|list|watch)\s", role);
        var deletable = Regex.Match(role, @"(?s)resources:\s+- secrets\s+resourceNames:\s+(?<names>(?:- \S+\s+)+)verbs:\s+- delete\s").Groups["names"].Value;
        string[] expectedDeletable = ["harness-local-ca", .. Enumerable.Range(2, 7).Select(generation => $"harness-local-ca-g{generation}"),
            "harness-device-ca", .. Enumerable.Range(2, 7).Select(generation => $"harness-device-ca-g{generation}")];
        Assert.Equal(expectedDeletable, Regex.Matches(deletable, @"- (\S+)").Select(match => match.Groups[1].Value).ToArray());
        // Nothing allows reading a key it may delete, and generation 9 can never be retired.
        Assert.DoesNotContain("g9", deletable, StringComparison.Ordinal);

        // A key is deleted only below the root the server's certificate was issued from, which this account cannot change.
        var secretsPolicy = Kind(rotator, "ValidatingAdmissionPolicy", "harness-root-rotator-secrets");
        Assert.Contains("failurePolicy: Fail", secretsPolicy, StringComparison.Ordinal);
        Assert.Contains("- DELETE", secretsPolicy, StringComparison.Ordinal);
        Assert.Contains("request.userInfo.username == 'system:serviceaccount:harness:harness-root-rotator'", secretsPolicy, StringComparison.Ordinal);
        Assert.Contains("variables.generation > 0 && variables.leafIssued && variables.generation < variables.leafGeneration", secretsPolicy, StringComparison.Ordinal);
        // Not a built-in kind: Kubernetes 1.36.6 can leave those frozen in a shared informer (root-rotator.yaml).
        Assert.Matches(@"(?s)paramKind:\s+apiVersion: cert-manager\.io/v1\s+kind: Certificate", secretsPolicy);
        // Fails closed, and the name list keeps that from reaching any other Secret. Every deletable name is listed.
        var guarded = Regex.Match(secretsPolicy, @"(?s)- secrets\s+resourceNames:\s+(?<names>(?:- \S+\s+)+)").Groups["names"].Value;
        Assert.Equal(expectedDeletable.Order(StringComparer.Ordinal).ToArray(),
            Regex.Matches(guarded, @"- (\S+)").Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal).ToArray());
        var secretsBinding = Kind(rotator, "ValidatingAdmissionPolicyBinding", "harness-root-rotator-secrets");
        Assert.Contains("name: harness-companion-tls", secretsBinding, StringComparison.Ordinal);
        Assert.Contains("parameterNotFoundAction: Deny", secretsBinding, StringComparison.Ordinal);
        // No policy may take a built-in kind as its parameter, or fail open when its parameter is missing.
        foreach (var manifest in Directory.EnumerateFiles(Path.Combine(RepositoryRoot, "deploy", "kubernetes"), "*.yaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(manifest);
            Assert.DoesNotContain("parameterNotFoundAction: Allow", text, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"paramKind:\s+apiVersion: v1\b", text);
        }
        Assert.DoesNotContain("harness-local-ca\n    verbs:\n      - get\n  # Kubernetes", role, StringComparison.Ordinal);

        var cronJob = Kind(rotator, "CronJob", "harness-root-rotator");
        Assert.Contains("concurrencyPolicy: Forbid", cronJob, StringComparison.Ordinal);
        Assert.Contains("serviceAccountName: harness-root-rotator", cronJob, StringComparison.Ordinal);
        // Its API address is reachable only from that node, as the server's is.
        var homeCronJob = Home("CronJob", "harness-root-rotator");
        Assert.Contains("kubernetes.io/hostname: k8s-cp-01", homeCronJob, StringComparison.Ordinal);
        // Its token dies with the Job's deadline, rather than the year Kubernetes gives a default mount.
        Assert.Contains("automountServiceAccountToken: false", cronJob, StringComparison.Ordinal);
        Assert.Contains("expirationSeconds: 900", cronJob, StringComparison.Ordinal);
        Assert.Contains("activeDeadlineSeconds: 900", cronJob, StringComparison.Ordinal);
        Assert.Contains("value: https://172.16.0.10:6443/", homeCronJob, StringComparison.Ordinal);
        Assert.Contains("- 172.16.0.10/32", Home("CiliumNetworkPolicy", "harness-root-rotator"), StringComparison.Ordinal);
        Assert.Contains("- --harness-root-rotator", cronJob, StringComparison.Ordinal);
        Assert.Contains("readOnlyRootFilesystem: true", cronJob, StringComparison.Ordinal);
        Assert.DoesNotContain("secretKeyRef", cronJob, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(cronJob, @"mountPath:"));
        Assert.Contains("mountPath: /var/run/secrets/kubernetes.io/serviceaccount", cronJob, StringComparison.Ordinal);
        Assert.DoesNotContain("secret:", cronJob, StringComparison.Ordinal);
        Assert.DoesNotContain("HARNESS_ROTATE_NOW", cronJob, StringComparison.Ordinal);
        Assert.DoesNotContain("ConnectionStrings", cronJob, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiAccess", cronJob, StringComparison.Ordinal);
        // A mode of the server image.
        Assert.Contains("image: harness-server:", cronJob, StringComparison.Ordinal);
        Assert.Matches(@"image: (ghcr\.io/kklouzal/)?harness-server:[0-9a-f]{12}\n", homeCronJob);

        var policy = Kind(rotator, "ValidatingAdmissionPolicy", "harness-root-rotator");
        Assert.Contains("request.userInfo.username == 'system:serviceaccount:harness:harness-root-rotator'", policy, StringComparison.Ordinal);
        Assert.Contains("failurePolicy: Fail", policy, StringComparison.Ordinal);
        foreach (var required in new[] { "^harness-local-ca-g[2-9]$", "^harness-device-ca-g[2-9]$", "^harness-cross-g[2-9]$", "^harness-retire-g[1-8]$", "object.type == 'kubernetes.io/tls'" })
            Assert.Contains(required, policy, StringComparison.Ordinal);
        // A later root is never a Certificate: nothing could carry a renewed root to a device.
        Assert.DoesNotContain("harness-selfsigned-bootstrap", policy, StringComparison.Ordinal);

        // What it can start is one generation past the root the server's certificate was issued from, and nothing else.
        var next = Kind(rotator, "ValidatingAdmissionPolicy", "harness-root-rotator-next-generation");
        Assert.Contains("failurePolicy: Fail", next, StringComparison.Ordinal);
        Assert.Contains("variables.leafIssued && variables.leafGeneration > 0 && variables.generation == variables.leafGeneration + 1", next, StringComparison.Ordinal);
        Assert.Matches(@"(?s)paramKind:\s+apiVersion: cert-manager\.io/v1\s+kind: Certificate", next);
        var nextBinding = Kind(rotator, "ValidatingAdmissionPolicyBinding", "harness-root-rotator-next-generation");
        Assert.Contains("name: harness-companion-tls", nextBinding, StringComparison.Ordinal);
        Assert.Contains("parameterNotFoundAction: Deny", nextBinding, StringComparison.Ordinal);
        Assert.Equal(Enumerable.Range(2, 8).Select(generation => $"harness-local-ca-g{generation}").ToArray(),
            Regex.Matches(Regex.Match(next, @"(?s)- secrets\s+resourceNames:\s+(?<names>(?:- harness\S+\s+)+)").Groups["names"].Value, @"- (\S+)").Select(match => match.Groups[1].Value).ToArray());
        Assert.Equal(Enumerable.Range(2, 8).Select(generation => $"harness-cross-g{generation}").ToArray(),
            Regex.Matches(Regex.Match(next, @"(?s)- certificaterequests\s+resourceNames:\s+(?<names>(?:- harness\S+\s+)+)").Groups["names"].Value, @"- (\S+)").Select(match => match.Groups[1].Value).ToArray());
        Assert.Contains("request.operation == 'UPDATE' && variables.name == 'harness-trust-bundle'", policy, StringComparison.Ordinal);

        var network = Kind(rotator, "CiliumNetworkPolicy", "harness-root-rotator");
        Assert.Contains("kube-apiserver", network, StringComparison.Ordinal);
        Assert.DoesNotContain("egressDeny", network, StringComparison.Ordinal);
    }

    [Fact]
    public void NetworkPolicyKeepsTheServerPodFromTheCompanionProxyToo()
    {
        var policy = Deploy("kubernetes/base/network-policy.yaml");
        Assert.Matches(@"(?s)app\.kubernetes\.io/component: companion-proxy", policy);
        // The home site adds its ingress controller and the three LoadBalancer addresses.
        var home = Home("CiliumNetworkPolicy", "harness-server-egress");
        Assert.Contains("app.kubernetes.io/component: companion-proxy", home, StringComparison.Ordinal);
        Assert.Contains("k8s:io.kubernetes.pod.namespace: ingress-nginx", home, StringComparison.Ordinal);
        Assert.Contains("172.16.8.19/32", home, StringComparison.Ordinal);
        Assert.Contains("172.16.8.17/32", home, StringComparison.Ordinal);
        Assert.Contains("172.16.8.18/32", home, StringComparison.Ordinal);
    }

    [Fact]
    public void TheKustomizationDeploysTheWholeBoundary()
    {
        var kustomization = Deploy("kubernetes/base/kustomization.yaml");
        foreach (var resource in new[] { "admission-policy.yaml", "root-rotator.yaml", "companion-proxy.yaml", "tls-automation-rbac.yaml", "network-policy.yaml" })
            Assert.Contains($"- {resource}", kustomization, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWebProxyRefusesTheCompanionFamilyAndServesNoClientCertificates()
    {
        var config = Deploy("nginx.conf");
        // Regex, so case and percent-encoding variants of the path are caught before the /api/ prefix.
        Assert.Contains("location ~* ^/api/companion(/|$) {", config, StringComparison.Ordinal);
        var family = config[config.IndexOf("location ~* ^/api/companion", StringComparison.Ordinal)..];
        Assert.Contains("return 404;", family[..family.IndexOf('}')], StringComparison.Ordinal);
        Assert.DoesNotContain("ssl_verify_client", config, StringComparison.Ordinal);
        Assert.DoesNotContain("ssl_client_certificate", config, StringComparison.Ordinal);
        var inherited = config[..config.IndexOf("location = /nginx-health {", StringComparison.Ordinal)];
        foreach (var header in new[] { "X-Harness-Client-Verify", "X-Harness-Client-Cert", "X-Harness-Companion-Proxy-Key" })
            Assert.Contains($"proxy_set_header {header} \"\";", inherited, StringComparison.Ordinal);
        // $scheme is what the HTTPS rule reads once NGINX terminates TLS.
        Assert.Contains("proxy_set_header X-Forwarded-Proto $scheme;", inherited, StringComparison.Ordinal);
        foreach (var start in new[] { "location /api/ {", "location ~* ^/api/(voice-device-audio" })
        {
            var location = config[config.IndexOf(start, StringComparison.Ordinal)..];
            Assert.DoesNotContain("proxy_set_header", location[..location.IndexOf('}')], StringComparison.Ordinal);
        }
        Assert.Contains("listen 8443 ssl;", config, StringComparison.Ordinal);
        Assert.Contains("include /run/harness-tls/tls-active.conf;", config, StringComparison.Ordinal);

        var web = Deploy("kubernetes/base/web.yaml");
        Assert.Matches(@"(?s)name: browser-tls\s+secret:\s+secretName: harness-tls\s+optional: true", web);
        var lan = Deploy("kubernetes/sites/home/web-lan.yaml");
        Assert.Matches(@"(?s)name: https\s+port: 443\s+targetPort: https", lan);
        // Port 80 stays for LAN recovery.
        Assert.Matches(@"(?s)name: harness-web-lan.*name: http\s+port: 80", lan);
        Assert.DoesNotContain("harness-companion-tls", web, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWebProxySendsHstsOnlyOverTls()
    {
        // scripts/test-web-compression.mjs and test-web-proxy-key.mjs check the served headers; this pins the
        // configuration they exercise. A year, no includeSubDomains or preload (other services share the parent
        // domain), and an empty value on plain HTTP, which add_header does not send.
        var config = Deploy("nginx.conf");
        var map = Regex.Match(config, @"map \$scheme \$harness_hsts \{(?<body>[^}]*)\}");
        Assert.True(map.Success, "nginx.conf must derive the HSTS value from $scheme");
        var entries = map.Groups["body"].Value.Split('\n').Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        Assert.Equal(["https \"max-age=31536000\";", "default \"\";"], entries);
        var headers = Deploy("nginx-security-headers.conf").Split('\n')
            .Where(line => line.Contains("Strict-Transport-Security", StringComparison.Ordinal) && !line.TrimStart().StartsWith('#'));
        Assert.Equal("add_header Strict-Transport-Security $harness_hsts always;", Assert.Single(headers).Trim());
        Assert.DoesNotContain("Strict-Transport-Security", Deploy("nginx-companion.conf"), StringComparison.Ordinal);
        // Every location that sets its own headers re-includes the snippet, so none of them drops HSTS.
        foreach (Match location in Regex.Matches(config, @"location [^{]*\{(?<body>(?:[^{}]|\{[^{}]*\})*)\}"))
        {
            var body = location.Groups["body"].Value;
            if (body.Contains("add_header", StringComparison.Ordinal))
                Assert.Contains("include /etc/nginx/snippets/harness-security-headers.conf;", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheCompanionProxyConfigurationMatchesTheContract()
    {
        var config = Deploy("nginx-companion.conf");
        foreach (var required in new[]
        {
            "ssl_protocols TLSv1.3;", "ssl_session_tickets off;", "ssl_session_cache off;", "client_max_body_size 256k;",
            "location /api/companion/ {", "proxy_set_header X-Harness-Client-Verify $ssl_client_verify;",
            "proxy_set_header X-Harness-Client-Cert $ssl_client_escaped_cert;", "include /run/harness-companion-key.conf;",
            "proxy_set_header X-Harness-Proxy-Key \"\";", "proxy_buffering off;", "proxy_read_timeout 60s;",
            "include /run/harness-tls/tls-active.conf;", "location = /healthz {", "listen 8081;"
        })
            Assert.Contains(required, config, StringComparison.Ordinal);
        // The hostname is named only by the certificate, and sockets must survive a reload.
        foreach (var path in new[] { "nginx-companion.conf", "nginx.conf", "nginx-tls-watcher.sh" })
        {
            var text = Deploy(path).Split('\n').Where(line => !line.TrimStart().StartsWith('#'));
            Assert.DoesNotContain(text, line => line.Contains("worker_shutdown_timeout", StringComparison.Ordinal));
        }
        Assert.DoesNotContain("server_name harness", config, StringComparison.Ordinal);
        var watcher = Deploy("nginx-tls-watcher.sh");
        Assert.Contains("ssl_reject_handshake on;", watcher, StringComparison.Ordinal);
        Assert.Contains("ssl_verify_client optional;", watcher, StringComparison.Ordinal);
        Assert.Contains("ssl_verify_depth 2;", watcher, StringComparison.Ordinal);
        Assert.Contains(@"cross-certificates.pem", watcher, StringComparison.Ordinal);
        var key = Deploy("nginx-proxy-key.sh");
        Assert.Contains("HARNESS_PROXY_KEY_VARIABLE", key, StringComparison.Ordinal);
        Assert.Contains("HARNESS_PROXY_KEY_HEADER", key, StringComparison.Ordinal);
    }

    [Fact]
    public void TheImagesBakeThePinnedPayloadsAndTheProxyRoles()
    {
        var server = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var toolchain = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.Companion/rust-toolchain.toml"));
        var channel = Regex.Match(toolchain, "channel = \"([^\"]+)\"").Groups[1].Value;
        Assert.Matches($@"FROM rust:{Regex.Escape(channel)}-slim-bookworm@sha256:[0-9a-f]{{64}} AS companion-toolchain", server);
        Assert.Contains($"ARG COMPANION_RUST_VERSION={channel}", server, StringComparison.Ordinal);
        Assert.Matches(@"FROM ubuntu:26\.04@sha256:[0-9a-f]{64} AS companion-linux", server);
        Assert.Contains("--target x86_64-unknown-linux-gnu", server, StringComparison.Ordinal);
        Assert.Contains("--target x86_64-pc-windows-gnu", server, StringComparison.Ordinal);
        Assert.Contains("cargo build --release --locked", server, StringComparison.Ordinal);
        Assert.Contains("COPY --from=companion-payloads /opt/harness/companion /opt/harness/companion", server, StringComparison.Ordinal);
        var ignore = File.ReadAllLines(Path.Combine(RepositoryRoot, ".dockerignore"));
        Assert.Contains("src/Harness.Companion/target", ignore);

        var web = File.ReadAllText(Path.Combine(RepositoryRoot, "web/Dockerfile"));
        Assert.Contains("/docker-entrypoint.d/16-harness-tls-watcher.sh", web, StringComparison.Ordinal);
        Assert.Contains("deploy/nginx-companion.conf /etc/nginx/companion/default.conf", web, StringComparison.Ordinal);
        Assert.Contains("/etc/nginx/nginx-companion.conf", web, StringComparison.Ordinal);
    }

    // Browser HTTPS terminates in harness-web's own NGINX (since 2026-11-04); Harness manages no Ingress
    // and its server account may not touch one.
    [Fact]
    public void TheServerManagesNoIngress()
    {
        var kubernetes = Path.Combine(RepositoryRoot, "deploy/kubernetes");
        foreach (var path in Directory.GetFiles(kubernetes, "*.yaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotMatch(@"(?m)^\s*-\s*ingresses\s*$", text);
            Assert.DoesNotContain("HttpsAutomation__ManageIngress", text, StringComparison.Ordinal);
            Assert.DoesNotContain("HttpsAutomation__IngressClassName", text, StringComparison.Ordinal);
        }
        Assert.Empty(Directory.GetFiles(kubernetes, "*ingress*", SearchOption.AllDirectories));
        Assert.Equal("172.16.8.18", EnvironmentValue(Home("Deployment", "harness-server"), "HttpsAutomation__ExternalAddress"));
    }

    [Fact]
    public void ComposeExposesTheAllowedHostsAndCarriesNoCompanionProxy()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        Assert.Contains("ApiAccess__AllowedHosts: ${HARNESS_ALLOWED_HOSTS:-}", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("CompanionProxyKey", compose, StringComparison.Ordinal);
    }
}
