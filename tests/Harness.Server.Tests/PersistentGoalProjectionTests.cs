using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PersistentGoalProjectionTests
{
    [Fact]
    public void ObserverOmitsRetractedProgressWithoutDeletingHistoryOrHidingConstraintBindings()
    {
        var constraint = Guid.NewGuid();
        var goal = new PersistentGoal(Guid.NewGuid(), 1, null, "Ship change", "active", 1,
            [new(Guid.NewGuid(), 2, "progress", "Consolidated result", null, false, 1),
             new(Guid.NewGuid(), 3, "progress", "Superseded activity log", null, true, 1),
             new(constraint, 4, "constraint", "Retired constraint", null, true, 1)], [constraint]);
        var state = new PersistentGoalState(1, 5, null, "Ship change", [goal]);
        var view = System.Text.Json.JsonSerializer.SerializeToElement(PersistentGoalStore.PromptView(state),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var projected = Assert.Single(view.GetProperty("goals").EnumerateArray());
        Assert.Equal(new[] { "d2", "d4" }, projected.GetProperty("details").EnumerateArray()
            .Select(detail => detail.GetProperty("detailRef").GetString()));
        Assert.Equal("d4", Assert.Single(projected.GetProperty("constraintRefs").EnumerateArray()).GetString());
        Assert.Equal(3, goal.Details.Count);
        Assert.DoesNotContain("Superseded activity log", view.GetRawText());
    }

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

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static string Text(int characters, string marker) => (marker + " " + new string('x', characters))[..characters];

    [Fact]
    public void ClosedGoalsAreCompactOutcomeRecordsWhileOpenGoalsKeepTheirDetails()
    {
        var openId = Guid.NewGuid();
        var satisfiedId = Guid.NewGuid();
        var cancelledId = Guid.NewGuid();
        var boundConstraint = Guid.NewGuid();
        var satisfied = new PersistentGoal(satisfiedId, 1, null, "Ship the parser fix", "satisfied", 4,
            [.. Enumerable.Range(0, 12).Select(i => new PersistentGoalDetail(Guid.NewGuid(), 10 + i, "progress",
                Text(900, "CLOSED_PROGRESS_" + i), null, false, 1)),
             new(boundConstraint, 30, "constraint", "Never deploy on Fridays", null, false, 1),
             new(Guid.NewGuid(), 31, "acceptance", "CLOSED_ACCEPTANCE parser tests pass", null, false, 1)], []);
        var cancelled = new PersistentGoal(cancelledId, 2, null, "Rewrite the lexer", "cancelled", 2,
            [new(Guid.NewGuid(), 32, "progress", "CANCELLED_PROGRESS investigation notes", null, false, 1)], []);
        var open = new PersistentGoal(openId, 3, null, "Release the next version", "active", 1,
            [new(Guid.NewGuid(), 33, "progress", "OPEN_PROGRESS build is green; release notes pending", null, false, 1),
             new(Guid.NewGuid(), 34, "dependency", "Requires the parser fix", satisfiedId, false, 1)], [boundConstraint]);
        var state = new PersistentGoalState(5, 40, openId, "Release", [satisfied, cancelled, open]);

        var projection = PersistentGoalProjection.Create(Guid.NewGuid(), state, 0);
        var rendered = GoalGuidance.Snapshot(projection);

        var closed = projection.Goals.Single(goal => goal.Id == satisfiedId);
        Assert.Equal("d30", Assert.Single(closed.Details).DetailRef);
        Assert.Empty(closed.ConstraintRefs!);
        Assert.Empty(projection.Goals.Single(goal => goal.Id == cancelledId).Details);
        Assert.Equal(2, projection.Goals.Single(goal => goal.Id == openId).Details.Count);
        Assert.Contains("- g1 [satisfied] Ship the parser fix", rendered);
        Assert.Contains("d30 constraint: Never deploy on Fridays", rendered);
        Assert.Contains("OPEN_PROGRESS", rendered);
        Assert.Contains("(related goal: g1)", rendered);
        Assert.Contains("listed by outcome only", rendered);
        Assert.DoesNotContain("CLOSED_PROGRESS", rendered);
        Assert.DoesNotContain("CLOSED_ACCEPTANCE", rendered);
        Assert.DoesNotContain("CANCELLED_PROGRESS", rendered);
        Assert.InRange(Encoding.UTF8.GetByteCount(rendered), 1, 2048);
        // Canonical state is untouched: history, the UI and reopening still own the details.
        Assert.Equal(14, state.Goals[0].Details.Count);

        // Reopening restores the retained details to the working projection.
        var reopened = state with { Goals = [satisfied with { State = "active" }, cancelled, open] };
        Assert.Contains("CLOSED_PROGRESS_11", GoalGuidance.Snapshot(PersistentGoalProjection.Create(Guid.NewGuid(), reopened, 0)));
    }

    [Fact]
    public void StoredProjectionsWrittenBeforeCompactionAreNormalizedOnRead()
    {
        var closedId = Guid.NewGuid();
        var stored = new GoalLedger("No primary goal selected.", [new("Finished work", "satisfied",
            [new("progress", "LEGACY_CLOSED_PROGRESS") { Id = Guid.NewGuid(), DetailRef = "d2" }])
        { Id = closedId, GoalRef = "g1", ConstraintRefs = [] }])
        { Version = 3, ScopeId = Guid.NewGuid() };
        var json = JsonSerializer.Serialize(stored, Web);
        Assert.Contains("LEGACY_CLOSED_PROGRESS", json);

        var parsed = GoalLedgerContract.ParseStored(json);
        Assert.Empty(Assert.Single(parsed.Goals).Details);
        Assert.DoesNotContain("LEGACY_CLOSED_PROGRESS", GoalGuidance.Snapshot(parsed));
        Assert.Equal(closedId, parsed.Goals[0].Id);
    }

    [Fact]
    public void ObserverViewOmitsClosedGoalDetailsUnlessBoundPendingOrRequested()
    {
        var closedId = Guid.NewGuid();
        var bound = Guid.NewGuid();
        var closed = new PersistentGoal(closedId, 1, null, "Finished migration", "satisfied", 3,
            [new(Guid.NewGuid(), 3, "progress", "CLOSED_PROGRESS migrated rows", null, false, 1),
             new(bound, 4, "constraint", "Keep the backup", null, false, 1),
             new(Guid.NewGuid(), 5, "progress", "PENDING_REVIEW corrected source", null, false, 2) { SupportPending = true }], []);
        var open = new PersistentGoal(Guid.NewGuid(), 2, null, "Verify the migration", "paused", 1,
            [new(Guid.NewGuid(), 6, "progress", "OPEN_PROGRESS row counts match", null, false, 1)], [bound]);
        var state = new PersistentGoalState(3, 7, null, "Deferred", [closed, open]);

        var view = Details(state);
        Assert.Equal(new[] { "d4", "d5" }, view["g1"]);
        Assert.Equal(new[] { "d6" }, view["g2"]);
        Assert.Equal(new[] { "d3", "d4", "d5" }, Details(state with { RequestedGoalAliases = [1] })["g1"]);
        Assert.Equal(new[] { "d3", "d4", "d5" }, Details(state with { RequestedHistoricalDetailAliases = [3] })["g1"]);
        Assert.False(GoalProgressSummary.HasEligibleProgress(state with { Goals = [closed] }));

        static Dictionary<string, string[]> Details(PersistentGoalState state) =>
            JsonSerializer.SerializeToElement(PersistentGoalStore.PromptView(state), Web).GetProperty("goals")
                .EnumerateArray().ToDictionary(goal => goal.GetProperty("goalRef").GetString()!,
                    goal => goal.GetProperty("details").EnumerateArray()
                        .Select(detail => detail.GetProperty("detailRef").GetString()!).ToArray());
    }

    // Many completed goals must not ratchet the ledger toward its budget: open work
    // keeps evidence, closed goals cost one outcome line. The view below follows the
    // store's bounded selection (all open goals plus the eight newest closed goals).
    [Fact]
    public void LongRunningConversationWithManyCompletedGoalsKeepsTheWorkingLedgerBounded()
    {
        var canonical = new Dictionary<Guid, PersistentGoal>();
        var header = new PersistentGoalState(0, 1, null, "No current actionable goal.", []);
        var scope = Guid.NewGuid();
        var openSizes = new List<int>();
        var idleSizes = new List<int>();
        for (var cycle = 0; cycle < 60; cycle++)
        {
            var started = Step(new
            {
                op = "add_goal",
                newRef = "new:work",
                parentRef = (string?)null,
                outcome = $"Fix playtest issue batch {cycle}",
                state = "active",
                origin = "user_explicit"
            },
                Enumerable.Range(0, 12).Select(i => (object)new
                {
                    op = "add_detail",
                    newRef = $"new:p{i}",
                    goalRef = "new:work",
                    kind = "progress",
                    text = Text(900, $"cycle {cycle} finding {i}")
                })
                .Append(new { op = "set_focus", goalRef = "new:work", explanation = "Fix the reported issues" }).ToArray());
            openSizes.Add(started);
            var work = canonical.Values.Single(goal => goal.State == "active");
            idleSizes.Add(Step(new { op = "set_state", goalRef = $"g{work.Alias}", state = "satisfied" }, []));
        }
        Assert.Equal(60, canonical.Values.Count(goal => goal.State == "satisfied"));
        Assert.All(canonical.Values, goal => Assert.Equal(12, goal.Details.Count));
        // Below the default 16,384 target even in the conservative UTF-8 byte unit.
        Assert.All(openSizes, size => Assert.InRange(size, 1, 16_384));
        Assert.All(idleSizes, size => Assert.InRange(size, 1, 2_048));
        Assert.True(idleSizes[^1] <= idleSizes[8] + 64, "Completed goals must not accumulate ledger size.");

        int Step(object first, object[] rest)
        {
            var evidence = Guid.NewGuid().ToString();
            var view = View();
            var operations = rest.Prepend(first).Select(operation =>
            {
                var node = JsonSerializer.SerializeToNode(operation, Web)!.AsObject();
                node["reason"] = "Observed in the conversation.";
                node["evidenceRefs"] = new System.Text.Json.Nodes.JsonArray(evidence);
                return node;
            }).ToArray();
            var next = PersistentGoalLedgerContract.Apply(JsonSerializer.Serialize(new { decision = "apply", operations }),
                view, new HashSet<string> { evidence });
            foreach (var goal in next.Goals) canonical[goal.Id] = goal;
            header = next with { Goals = [] };
            var current = View();
            return Encoding.UTF8.GetByteCount(GoalGuidance.Snapshot(PersistentGoalProjection.Create(scope, current, current.Complete ? 0 : 1)));
        }
        PersistentGoalState View()
        {
            var open = canonical.Values.Where(goal => !PersistentGoalState.IsClosed(goal.State));
            var closed = canonical.Values.Where(goal => PersistentGoalState.IsClosed(goal.State)).OrderByDescending(goal => goal.Alias).Take(8);
            var goals = open.Concat(closed).OrderBy(goal => goal.Alias).ToArray();
            return header with { Goals = goals, Complete = goals.Length == canonical.Count };
        }
    }
}
