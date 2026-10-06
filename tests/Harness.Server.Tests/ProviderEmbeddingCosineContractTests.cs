using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderEmbeddingCosineContractTests
{
    [Fact]
    public void FiniteComponentsDoNotMakeZeroUnderflowOrOverflowNormsUsable()
    {
        foreach (var vector in new[]
        {
            new[] { 0f, 0f }, new[] { -0f, 0f },
            new[] { float.Epsilon, -float.Epsilon }, new[] { 1e-30f, 1e-30f },
            new[] { float.MaxValue, 0f }, new[] { 1e20f, -1e20f },
            // Individual squares are finite; their aggregate is not.
            new[] { 1.4e19f, 1.4e19f }
        })
        {
            Assert.All(vector, value => Assert.True(float.IsFinite(value)));
            Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateEmbedding(vector, vector.Length));
        }
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(-3f, 4f)]
    [InlineData(1e-10f, -1e-10f)]
    [InlineData(1e10f, -1e10f)]
    public void UsableVectorsRetainExactComponentsDimensionsAndArrayIdentity(float first, float second)
    {
        var vector = new[] { first, second };
        var original = vector.Select(BitConverter.SingleToInt32Bits).ToArray();
        Assert.Same(vector, ProviderResultContract.ValidateEmbedding(vector, 2));
        Assert.Equal(original, vector.Select(BitConverter.SingleToInt32Bits));
    }

    [Fact]
    public void DimensionsAndNonfiniteComponentsRemainMandatory()
    {
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateEmbedding(null, 2));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateEmbedding([1f], 2));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateEmbedding([1f, float.NaN], 2));
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateEmbedding([1f, float.PositiveInfinity], 2));
    }
}
