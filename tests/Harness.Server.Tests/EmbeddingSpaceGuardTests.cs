using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class EmbeddingSpaceGuardTests
{
    [Theory]
    [InlineData(3, 4, new double[0], "Changed")]
    [InlineData(3, 3, new double[0], "Same")]
    [InlineData(3, 3, new[] { 0.9999, 0.95 }, "Same")]
    [InlineData(3, 3, new[] { 0.12, -0.3, 0.9499 }, "Changed")]
    [InlineData(3, 3, new[] { 0.999, 0.1 }, "Inconclusive")]
    [InlineData(768, 1536, new[] { 0.999 }, "Changed")]
    public void VerdictRequiresUnanimousSimilarityEvidenceOrAWidthChange(
        int configured, int observed, double[] similarities, string expected) =>
        Assert.Equal(Enum.Parse<EmbeddingSpaceVerdict>(expected),
            EmbeddingSpaceGuard.Classify(configured, observed, similarities));

    [Fact]
    public void GenerationZeroKeepsLegacyFingerprintsAndEachGenerationIsDistinct()
    {
        var provider = new ProviderConfig(Guid.Parse("11111111-1111-4111-8111-111111111111"),
            Guid.Parse("22222222-2222-4222-8222-222222222222"), "Embeddings", "llama.cpp",
            new Uri("http://embeddings.test:8080/"), "model.gguf", TimeSpan.FromSeconds(120), true, 0,
            1536, "{\"baseUrl\":\"http://embeddings.test:8080/\",\"embeddingDimensions\":1536}");
        // Independent oracle of the pre-generation formula: vectors indexed before this
        // field existed must not be rebuilt merely because the server was upgraded.
        string[] legacyFields = [provider.Id.ToString("D"), provider.Type, provider.BaseUrl!.OriginalString,
            provider.Model, "1536", provider.ConfigurationJson, "120", EmbeddingIndexProfile.PolicyVersion];
        var legacy = SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(legacyFields.Select(field =>
            Encoding.UTF8.GetByteCount(field).ToString(CultureInfo.InvariantCulture) + ":" + field))));

        // The space identity omits the request timeout (it cannot change a vector). The attempt
        // identity of index jobs and failures is the former formula and the attempt version, so a
        // release that indexes more tries what an earlier one gave up, and the vectors stay.
        string[] attemptFields = [.. legacyFields, EmbeddingIndexProfile.AttemptVersion];
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(attemptFields.Select(field =>
            Encoding.UTF8.GetByteCount(field).ToString(CultureInfo.InvariantCulture) + ":" + field)))), EmbeddingIndexProfile.AttemptFingerprint(provider));
        string[] spaceFields = [.. legacyFields.Where((_, index) => index != 6)];
        var space = SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(spaceFields.Select(field =>
            Encoding.UTF8.GetByteCount(field).ToString(CultureInfo.InvariantCulture) + ":" + field))));
        Assert.Equal(space, EmbeddingIndexProfile.Fingerprint(provider));
        Assert.Equal(space, EmbeddingIndexProfile.Fingerprint(provider with { RequestTimeout = TimeSpan.FromSeconds(30) }));
        Assert.NotEqual(EmbeddingIndexProfile.AttemptFingerprint(provider),
            EmbeddingIndexProfile.AttemptFingerprint(provider with { RequestTimeout = TimeSpan.FromSeconds(30) }));
        var first = EmbeddingIndexProfile.Fingerprint(provider with { EmbeddingSpaceGeneration = 1 });
        var second = EmbeddingIndexProfile.Fingerprint(provider with { EmbeddingSpaceGeneration = 2 });
        Assert.NotEqual(legacy, first);
        Assert.NotEqual(first, second);
    }
}
