using Xunit;

namespace Harness.Server.Tests;

public sealed class PersistentGoalProjectionTests
{
    [Fact]
    public void WorkingProjectionPreservesHierarchyBindingsAndDependenciesWithCompactReferences()
    {
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var constraintId = Guid.NewGuid();
        var parent = new PersistentGoal(parentId, 1, null, "Deliver change", "active", 1,
            [new(constraintId, 3, "constraint", "Approval before deployment", null, false, 1)], []);
        var child = new PersistentGoal(childId, 2, parentId, "Test change", "active", 1,
            [new(Guid.NewGuid(), 4, "dependency", "Requires review", parentId, false, 1)], [constraintId]);
        var state = new PersistentGoalState(1, 5, childId, "Test change", [child, parent]);
        var projection = PersistentGoalProjection.Create(Guid.NewGuid(), state, 1);
        var decoded = PersistentGoalProjection.Parse(PersistentGoalProjection.Serialize(projection));
        var projectedChild = Assert.Single(decoded.Goals, goal => goal.Id == childId);
        Assert.Equal("g2", projectedChild.GoalRef);
        Assert.Equal("g1", projectedChild.ParentRef);
        Assert.Equal("d3", Assert.Single(projectedChild.ConstraintRefs!));
        Assert.Equal("g1", Assert.Single(projectedChild.Details).RelatedGoalRef);
        Assert.True(decoded.HistoryAvailable);
        Assert.Equal(0, decoded.OmittedGoalCount);
        var rendered = GoalLedgerContract.Render(decoded, 99);
        Assert.Contains("g2 [active] Test change (parent: g1)", rendered);
        Assert.Contains("Bound constraints: d3", rendered);
        Assert.Contains("d4 dependency: Requires review (related goal: g1)", rendered);
        Assert.Contains("Children inherit ancestor constraints", rendered);
        Assert.DoesNotContain(parentId.ToString(), rendered);
        Assert.DoesNotContain("99", rendered);

        var retired = state with { Goals = [parent with { Details = [parent.Details[0] with { Retracted = true }] }, child] };
        Assert.Empty(PersistentGoalProjection.Create(Guid.NewGuid(), retired, 0).Goals.Single(goal => goal.Id == childId).ConstraintRefs!);
        Assert.Throws<GoalLedgerUnavailableException>(() => PersistentGoalProjection.Create(Guid.NewGuid(), state with { Goals = [child] }, 0));
    }
}
