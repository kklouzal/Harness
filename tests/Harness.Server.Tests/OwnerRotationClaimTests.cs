using Xunit;

namespace Harness.Server.Tests;

public sealed class OwnerRotationClaimTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");

    [Fact]
    public void EachPassStartsAfterTheOwnerLastVisited()
    {
        var rotation = new OwnerRotation();
        Assert.Equal([A, B, C], rotation.Order([A, B, C]));
        rotation.Served(A);
        Assert.Equal([B, C, A], rotation.Order([A, B, C]));
        rotation.Served(C);
        Assert.Equal([A, B, C], rotation.Order([A, B, C]));
    }

    [Fact]
    public void AnOwnerWhoLeftDoesNotCostTheNextOwnerItsTurn()
    {
        var rotation = new OwnerRotation();
        rotation.Served(B);
        Assert.Equal([C, A], rotation.Order([A, C]));
        Assert.Empty(rotation.Order([]));
    }
}
