using Xunit;

namespace Harness.Server.Tests;

public sealed class SseBaselineIdGeneratorTests
{
    private static readonly Guid Epoch = Guid.Parse("12345678-1234-5678-9abc-def012345678");

    [Fact]
    public void AllocatesExactGrammarAndStrictlyIncreasingCountersWithinEpoch()
    {
        var generator = new SseBaselineIdGenerator(Epoch);

        Assert.Equal("v1.12345678123456789abcdef012345678.1", generator.Next());
        Assert.Equal("v1.12345678123456789abcdef012345678.2", generator.Next());
        Assert.Equal("v1.12345678123456789abcdef012345678.3", generator.Next());
    }

    [Fact]
    public async Task ConcurrentAllocationIsUniqueAndContiguous()
    {
        const int count = 1_000;
        var generator = new SseBaselineIdGenerator(Epoch);

        var ids = await Task.WhenAll(Enumerable.Range(0, count)
            .Select(_ => Task.Run(generator.Next)));

        Assert.Equal(count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ids, id => Assert.Matches(
            "^v1\\.12345678123456789abcdef012345678\\.[1-9][0-9]*$", id));
        Assert.Equal(
            Enumerable.Range(1, count).Select(value => (long)value),
            ids.Select(ParseCounter).Order());
    }

    [Fact]
    public void SeparateGeneratorsUseSeparateProcessEpochs()
    {
        var first = new SseBaselineIdGenerator().Next();
        var second = new SseBaselineIdGenerator().Next();

        Assert.NotEqual(ParseEpoch(first), ParseEpoch(second));
    }

    private static string ParseEpoch(string id) => id.Split('.')[1];
    private static long ParseCounter(string id) => long.Parse(id.Split('.')[2]);
}
