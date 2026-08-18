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
}
