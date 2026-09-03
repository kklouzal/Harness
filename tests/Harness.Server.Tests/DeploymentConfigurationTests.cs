using System.Text.RegularExpressions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DeploymentConfigurationTests
{
    private static string RepositoryRoot => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "../../../../../"));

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

        foreach (var package in new[]
                 {
                     "ccache", "cmake", "ffmpeg", "fzf", "gdb", "gdbserver", "git-lfs", "jq",
                     "ripgrep", "sqlite3", "strace", "tmux", "unzip", "valgrind", "wget", "xxd"
                 })
            Assert.Matches($@"(?m)^\s+{Regex.Escape(package)}\s*\\?$", dockerfile);
    }

    [Fact]
    public void KubernetesPersistentStorageHasUniformDeploymentProvenance()
    {
        var yaml = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/workspace-storage.yaml"));
        var resources = yaml.Split("---", StringSplitOptions.TrimEntries);

        Assert.Equal(6, resources.Length);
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
    public void CloakRuntimeIsPinnedAndUsesDedicatedPersistentSecretState()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "compose.yaml"));
        var kubernetes = File.ReadAllText(Path.Combine(
            RepositoryRoot, "deploy/kubernetes/server.yaml"));
        var dockerfile = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.Server/Dockerfile"));
        var package = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src/Harness.CloakAdapter/package.json"));

        Assert.Contains("FROM node:24.13.1-bookworm-slim AS cloak-adapter", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("\"@cloak-software/bot-sdk\": \"0.4.0\"", package,
            StringComparison.Ordinal);
        Assert.Contains("channel-data:/var/lib/harness/channels", compose,
            StringComparison.Ordinal);
        Assert.Contains("Channels__Cloak__StatePath: /var/lib/harness/channels/cloak",
            compose, StringComparison.Ordinal);
        Assert.Matches(
            @"(?s)name: channel-state\s+mountPath: /var/lib/harness/channels",
            kubernetes);
    }
}
