using Xunit;

namespace Harness.Server.Tests;

public sealed class OwnerVisitRotationTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");

    [Fact]
    public void EachPassStartsAfterTheOwnerLastVisited()
    {
        var rotation = new OwnerVisitRotation();
        Assert.Equal([A, B, C], rotation.Order([A, B, C]));
        rotation.Visited(A);
        Assert.Equal([B, C, A], rotation.Order([A, B, C]));
        rotation.Visited(C);
        Assert.Equal([A, B, C], rotation.Order([A, B, C]));
    }

    [Fact]
    public void AnOwnerWhoLeftRestartsTheOrder()
    {
        var rotation = new OwnerVisitRotation();
        rotation.Visited(B);
        Assert.Equal([A, C], rotation.Order([A, C]));
        Assert.Empty(rotation.Order([]));
    }
}
