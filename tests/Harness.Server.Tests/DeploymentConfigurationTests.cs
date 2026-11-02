using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DeploymentConfigurationTests
{
    [Theory]
    [InlineData("compose.yaml", "exec-init:", "command:")]
    [InlineData("deploy/kubernetes/server.yaml", "name: initialize-workspace-permissions", "resources:")]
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

    private static string RepositoryRoot => Path.GetFullPath(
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

        var settings = HttpsAutomationSettings.FromConfiguration(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        using var automation = new KubernetesHttpsAutomation(settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<KubernetesHttpsAutomation>.Instance);
        using var ingress = JsonDocument.Parse(JsonSerializer.Serialize(automation.Ingress("harness.example.test")));
        var annotations = ingress.RootElement.GetProperty("metadata").GetProperty("annotations");
        Assert.Equal(AttachmentLimits.MaxMultipartBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            annotations.GetProperty("nginx.ingress.kubernetes.io/proxy-body-size").GetString());
    }

    [Fact]
    public void ReviewArtifactsAreExcludedWithoutChangingApplicationBuildInputs()
    {
        var patterns = File.ReadAllLines(Path.Combine(RepositoryRoot, ".dockerignore"))
            .Where(line => !line.StartsWith('#') && !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Trim()).ToArray();
        Assert.Contains("review", patterns);
        Assert.Contains("CLEANUP*.md", patterns);
        Assert.Contains("REMEDIATION*.md", patterns);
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
        var yaml = File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes/server.yaml"));

        Assert.Matches(@"(?s)name: Embeddings__BaseUrl\s+value: http://192\.168\.1\.250:18081/", yaml);
        Assert.Matches(@"(?s)name: Embeddings__Model\s+value: /models/Qwen3-Embedding-4B-Q8_0\.gguf", yaml);
        Assert.Matches(@"(?s)name: Embeddings__Dimensions\s+value: \""2560\""", yaml);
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

    [Fact]
    public void ExecutionRuntimeProvidesPortableEnvironmentAndGeneralPurposeTools()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var kubernetes = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/server.yaml"));
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));

        Assert.Contains("shm_size: 1gb", compose, StringComparison.Ordinal);
        Assert.Matches(
            "(?s)" + Regex.Escape("trap 'init_exit=$$?; chown 1654:1654 /workspaces || init_exit=1; chmod 0750 /workspaces || init_exit=1; exit \"$${init_exit}\"' EXIT")
            + @"\s+chown 0:0 /workspaces\s+chmod 0700 /workspaces\s+if \[ -e /workspaces/\.harness-volume \] \|\| \[ -L /workspaces/\.harness-volume \]; then\s+test ! -L /workspaces/\.harness-volume\s+test -f /workspaces/\.harness-volume\s+else\s+install -m 0640 -o 1654 -g 1654 /dev/null /workspaces/\.harness-volume\s+fi\s+chown 1654:1654 /workspaces/\.harness-volume\s+chmod 0640 /workspaces/\.harness-volume\s+chown 1654:1654 /workspaces\s+chmod 0750 /workspaces\s+trap - EXIT",
            compose);
        Assert.Contains("curl --silent --fail --unix-socket /run/harness-exec/runtime.sock",
            compose, StringComparison.Ordinal);
        Assert.Contains(
            "HARNESS_EXEC_LOCALE: ${HARNESS_EXEC_LOCALE:-en_US.UTF-8}",
            compose,
            StringComparison.Ordinal);
        Assert.Contains(
            "HARNESS_EXEC_TIME_ZONE: ${HARNESS_EXEC_TIME_ZONE:-America/Phoenix}",
            compose,
            StringComparison.Ordinal);

        Assert.Matches(
            @"(?s)name: execution-shared-memory\s+emptyDir:\s+medium: Memory\s+sizeLimit: 1Gi",
            kubernetes);
        Assert.Matches(
            @"(?s)name: HARNESS_EXEC_LOCALE\s+value: en_US\.UTF-8.*name: HARNESS_EXEC_TIME_ZONE\s+value: America/Phoenix",
            kubernetes);
        Assert.Equal(2, Regex.Matches(
            kubernetes,
            "curl --silent --fail --unix-socket /run/harness-exec/runtime\\.sock").Count);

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
        var kubernetes = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/server.yaml"));
        var launcher = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.ExecLauncher/launcher.c"));

        Assert.Contains("/tmp:size=1073741824,mode=1777", compose, StringComparison.Ordinal);
        Assert.Matches(
            @"(?s)name: execution-temporary-files\s+emptyDir:\s+medium: Memory\s+sizeLimit: 1Gi",
            kubernetes);
        Assert.Matches(
            @"(?s)- name: exec-runtime.*?limits:\s+cpu: \""2\""\s+memory: 3Gi.*?name: execution-temporary-files\s+mountPath: /tmp",
            kubernetes);
        Assert.Matches(
            @"(?s)chmod 1777 /exec-tmp.*?name: execution-temporary-files\s+mountPath: /exec-tmp",
            kubernetes);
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

        Assert.Equal("0.1.22", package.RootElement.GetProperty("dependencies")
            .GetProperty("@playwright/cli").GetString());
        Assert.Equal("0.1.22", locked.RootElement.GetProperty("packages")
            .GetProperty("node_modules/@playwright/cli").GetProperty("version").GetString());
        Assert.Equal("1.64.0-alpha-1790635538000", locked.RootElement.GetProperty("packages")
            .GetProperty("node_modules/playwright-core").GetProperty("version").GetString());
        Assert.Contains("FROM node:24.22.1-bookworm-slim AS browser-tools", dockerfile,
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
            RepositoryRoot, "deploy/kubernetes/workspace-storage.yaml"));
        var resources = yaml.Split("---", StringSplitOptions.TrimEntries);

        Assert.Equal(12, resources.Length);
        var expectedVolumes = new[]
        {
            "harness-workspaces", "harness-codex-home", "harness-channel-state",
            "harness-web-search-state", "harness-claude-home", "harness-tools"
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
            RepositoryRoot, "deploy/kubernetes/server.yaml"));
        var rbac = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/tls-automation-rbac.yaml"));
        var kustomization = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/kustomization.yaml"));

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
        Assert.False(File.Exists(Path.Combine(RepositoryRoot, "deploy/kubernetes/ingress.yaml")));
    }

    [Fact]
    public void CloakRuntimeIsPinnedAndUsesDedicatedPersistentSecretState()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var kubernetes = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/server.yaml"));
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var package = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.CloakAdapter/package.json"));

        Assert.Contains("FROM node:24.22.1-bookworm-slim AS cloak-adapter", dockerfile,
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
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var kubernetes = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/server.yaml"));
        string Argument(string name) => Assert.Single(Regex.Matches(
            dockerfile, $@"(?m)^ARG {name}=(\S+)$")).Groups[1].Value;
        string ComposeValue(string name) => Assert.Single(Regex.Matches(
            compose, $@"(?m)^\s+{name}: (.+)$")).Groups[1].Value.TrimEnd();
        string KubernetesValue(string name) => Assert.Single(Regex.Matches(
            kubernetes, $@"(?m)^\s+- name: {name}\r?\n\s+value: (.+)$")).Groups[1].Value.TrimEnd();

        // The image build checks each binary's --version output in these exact forms.
        Assert.Contains("--version)\" = \"codex-cli ${CODEX_VERSION}\"", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("--version)\" = \"${CLAUDE_CODE_VERSION} (Claude Code)\"", dockerfile,
            StringComparison.Ordinal);
        Assert.Equal(CodexSettings.DefaultRequiredVersion, "codex-cli " + Argument("CODEX_VERSION"));
        Assert.Equal(ClaudeCodeSettings.NativeVersion, Argument("CLAUDE_CODE_VERSION"));
        Assert.Equal(ClaudeCodeSettings.NativeVersion + " (Claude Code)",
            ClaudeCodeSettings.DefaultRequiredVersion);
        foreach (var (name, admitted) in new[]
        {
            ("Codex__RequiredVersion", CodexSettings.DefaultRequiredVersion),
            ("ClaudeCode__RequiredVersion", ClaudeCodeSettings.DefaultRequiredVersion),
        })
        {
            Assert.Equal(admitted, ComposeValue(name));
            Assert.Equal(admitted, KubernetesValue(name));
        }
    }

    [Fact]
    public void RemoteProjectStorageConfinesPrivilegeToTheHelperAndPropagatesMountsToBothContainers()
    {
        string Read(string file) => File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes", file));
        var server = Read("server.yaml");
        var helper = Read("storage-helper.yaml");
        var credentials = Read("storage-credentials.yaml");
        var kustomization = Read("kustomization.yaml");
        var workspaceStorage = Read("workspace-storage.yaml");
        string Section(string start, string end) => server[server.IndexOf(start, StringComparison.Ordinal)..server.IndexOf(end, StringComparison.Ordinal)];
        var init = Section("- name: initialize-workspace-permissions", "      containers:");
        var core = Section("        - name: server\n", "        - name: exec-runtime");
        var execution = Section("        - name: exec-runtime", "      securityContext:\n        fsGroup");

        // New shares beneath projects/<id> reach the server and sidecar without a Pod restart.
        Assert.Matches(@"name: workspaces\s+mountPath: /var/lib/harness/workspaces\s+mountPropagation: HostToContainer", core);
        Assert.Matches(@"name: workspaces\s+mountPath: /workspaces\s+mountPropagation: HostToContainer", execution);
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
        Assert.Contains("claimName: harness-storage-credentials", server, StringComparison.Ordinal);
        Assert.Contains("path: /srv/harness/storage-credentials", credentials, StringComparison.Ordinal);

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
        Assert.Contains("kubernetes.io/hostname: k8s-cp-01", helper, StringComparison.Ordinal);
        Assert.Contains("hostNetwork: true", helper, StringComparison.Ordinal);
        Assert.Contains("privileged: true", helper, StringComparison.Ordinal);
        Assert.Contains("readOnlyRootFilesystem: true", helper, StringComparison.Ordinal);
        Assert.Matches(@"name: workspaces\s+mountPath: /srv/harness/workspaces\s+mountPropagation: Bidirectional", helper);
        Assert.Matches(@"name: workspaces\s+hostPath:\s+path: /srv/harness/workspaces\s+type: Directory\n", helper);
        Assert.Contains("path: /srv/harness/workspaces", workspaceStorage, StringComparison.Ordinal);
        Assert.Matches(@"name: credentials\s+emptyDir:\s+medium: Memory", helper);
        var image = Regex.Match(server, @"image: harness-server:(?<tag>\S+)").Groups["tag"].Value;
        Assert.Contains($"image: harness-storage-helper:{image}", helper, StringComparison.Ordinal);
        Assert.Contains("- storage-helper.yaml", kustomization, StringComparison.Ordinal);
        Assert.Contains("- storage-credentials.yaml", kustomization, StringComparison.Ordinal);

        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "src/Harness.StorageHelper/Dockerfile"));
        Assert.Contains("nfs-common cifs-utils", dockerfile, StringComparison.Ordinal);
        Assert.Contains("harness-record-container-packages apt", dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public void UpstreamCredentialKeyIsAnOptionalServerOnlyReadOnlySecret()
    {
        var kubernetes = File.ReadAllText(Path.Combine(RepositoryRoot, "deploy/kubernetes/server.yaml"));
        Assert.Matches(@"(?s)name: Upstream__CredentialKeyPath\s+value: /var/lib/harness/upstream-key/credential-key", kubernetes);
        Assert.Matches(@"(?s)- name: upstream-credential-key\s+secret:\s+secretName: harness-upstream-credential-key\s+optional: true\s+defaultMode: 288", kubernetes);
        // Mounted once, read-only, and only in the server container (never the execution sidecar).
        var mounts = Regex.Matches(kubernetes, @"- name: upstream-credential-key\s+mountPath: (?<path>\S+)\s+readOnly: true");
        Assert.Equal("/var/lib/harness/upstream-key", Assert.Single(mounts).Groups["path"].Value);
        var exec = kubernetes[kubernetes.IndexOf("- name: exec-runtime", StringComparison.Ordinal)..];
        Assert.DoesNotContain("upstream-credential-key\n              mountPath", exec[..exec.IndexOf("volumes:", StringComparison.Ordinal)],
            StringComparison.Ordinal);
        Assert.True(kubernetes.IndexOf("- name: upstream-credential-key\n              mountPath", StringComparison.Ordinal)
            < kubernetes.IndexOf("- name: exec-runtime", StringComparison.Ordinal));
    }
}
