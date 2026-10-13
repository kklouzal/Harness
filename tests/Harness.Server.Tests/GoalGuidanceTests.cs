using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalGuidanceTests
{
    internal static readonly Guid Scope = Guid.Parse("11111111-1111-1111-1111-111111111111");
    internal static readonly Guid Node = Guid.Parse("22222222-2222-2222-2222-222222222222");
    internal static readonly Guid Detail = Guid.Parse("33333333-3333-3333-3333-333333333333");
    internal static GoalLedger Ledger(string progress = "Targeted tests pass; live verification is pending.") => new(
        "Verify the authorized change", [new("Verify without deploying", "active", [new("progress", progress)
        { Id = Detail, DetailRef = "d2" }]) { Id = Node, GoalRef = "g1" }])
    { Version = 3, ScopeId = Scope, PrimaryGoalId = Node };

    [Fact]
    public void InitialSnapshotAndUnchangedStateHaveDifferentMeaning()
    {
        var first = Ledger();
        var snapshot = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(null, first));
        Assert.True(snapshot.Critical);
        Assert.True(snapshot.Snapshot);
        Assert.Contains("live verification is pending", snapshot.Content);
        Assert.Null(GoalGuidance.Compare(first, Ledger()));
        Assert.Equal(GoalLedgerProjection.From(first, 2), GoalLedgerProjection.From(Ledger(), 2));
    }

    [Fact]
    public void ProgressNoticeContainsCompleteChangedValuesNotACharacterPatch()
    {
        var change = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(Ledger(), Ledger("Integration checks now pass; live verification remains pending.")));
        Assert.False(change.Critical);
        Assert.False(change.Snapshot);
        Assert.Contains("d2 progress: Integration checks now pass; live verification remains pending.", change.Content);
        Assert.DoesNotContain("Targeted tests pass", change.Content);
        Assert.Contains("not a new user request", change.Content);
    }

    [Fact]
    public void FocusSelectionAndRestrictionsBypassProgressCooldown()
    {
        var before = Ledger();
        var cleared = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, before with { PrimaryGoalId = null, Focus = "Wait for authorization" }));
        Assert.True(cleared.Critical);
        Assert.Contains("Primary goal: none", cleared.Content);
        var constraint = new GoalLedgerDetail("constraint", "Do not deploy without explicit approval.") { Id = Guid.NewGuid(), DetailRef = "d3" };
        var after = before with { Goals = [before.Goals[0] with { Details = [.. before.Goals[0].Details, constraint] }] };
        var changed = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, after));
        Assert.True(changed.Critical);
        Assert.True(GoalGuidance.Eligible(changed, DateTimeOffset.UtcNow, 4096, 500, DateTimeOffset.UtcNow, out _));
        Assert.False(Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, before with { Focus = "Continue verification" })).Critical);
    }

    [Fact]
    public void MissingWholeNodeIsNotCancellationButCanonicalTerminalStateCanBeDelivered()
    {
        var before = Ledger();
        var bounded = before with { Goals = [], HistoryAvailable = true, OmittedGoalCount = 1 };
        Assert.Null(GoalGuidance.Compare(before, bounded));
        var known = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, bounded, [new(Node, "cancelled")]));
        Assert.True(known.Critical);
        Assert.Contains("g1 now has canonical state [cancelled]", known.Content);
        Assert.DoesNotContain("Targeted tests", known.Content);
        var complete = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, bounded, [new(Node, "satisfied")], forceSnapshot: true));
        Assert.Contains("[satisfied]", complete.Content);
        Assert.True(complete.Snapshot);
        var retiredDetail = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, before with { Goals = [before.Goals[0] with { Details = [] }] }));
        Assert.Contains("Withdrawn detail: d2", retiredDetail.Content);
    }

    [Fact]
    public void CompletionRetiresAGoalsDetailsWithOneClosureLineAndForgetsThemAfterDelivery()
    {
        var progress = Enumerable.Range(0, 12).Select(i => new GoalLedgerDetail("progress", $"PROGRESS_{i} observed")
        { Id = Guid.NewGuid(), DetailRef = "d" + (10 + i) }).ToArray();
        var before = Ledger() with { Goals = [Ledger().Goals[0] with { Details = progress }] };
        var completed = PersistentGoalProjection.Compact(before with
        {
            PrimaryGoalId = null,
            Focus = "No primary goal selected.",
            Goals = [before.Goals[0] with { State = "satisfied" }]
        });
        Assert.Empty(completed.Goals[0].Details);

        var change = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, completed));
        Assert.True(change.Critical);
        Assert.Contains("g1 [satisfied] Verify without deploying; parent: none", change.Content);
        Assert.Contains("Details previously listed for g1 are closed history", change.Content);
        Assert.DoesNotContain("Withdrawn detail", change.Content);
        Assert.DoesNotContain("PROGRESS_", change.Content);
        var snapshot = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, completed, forceSnapshot: true));
        Assert.Equal(1, snapshot.Content.Split("closed history with its").Length - 1);
        Assert.DoesNotContain("Withdrawn detail", snapshot.Content);

        // An open goal still reports each withdrawn detail explicitly.
        var withdrawn = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before,
            before with { Goals = [before.Goals[0] with { Details = progress[1..] }] }));
        Assert.Contains("Withdrawn detail: d10", withdrawn.Content);

        // A closed goal leaving the bounded view is remembered only by identity/state.
        var delivered = GoalGuidance.AfterDelivery(before, before with { Goals = [], HistoryAvailable = true },
            [new(Node, "satisfied")]);
        var remembered = Assert.Single(delivered.Goals);
        Assert.Equal("satisfied", remembered.State);
        Assert.Empty(remembered.Details);
        Assert.Null(GoalGuidance.Compare(delivered, delivered));
    }

    [Theory]
    [InlineData(59, 0, 1, false, "progress_cooldown")]
    [InlineData(60, 0, 1, true, "pending")]
    [InlineData(120, 4000, 96, true, "pending")]
    [InlineData(120, 4000, 97, false, "progress_budget")]
    [InlineData(120, 4096, 0, false, "progress_budget")]
    public void ProgressHasIndependentTimeAndCumulativeBounds(int seconds, int used, int cost, bool expected, string reason)
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, GoalGuidance.Eligible(new("changed", false, false), start, used, cost, start.AddSeconds(seconds), out var actual));
        Assert.Equal(reason, actual);
    }

    [Fact]
    public void CompleteToolGroupsPrecedeGuidanceRegardlessOfTheFirstSourceAnchor()
    {
        var user = Guid.NewGuid(); var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var input = new[] { HarnessMessage.User("task").WithSource(user),
            HarnessMessage.Assistant(null, [new("a", "exec", "{}"), new("b", "exec", "{}")]),
            HarnessMessage.ToolResult("a", "first result").WithSource(a), HarnessMessage.ToolResult("b", "second result").WithSource(b) };
        var frame = Frame(a, "Updated progress");
        var result = GoalGuidance.Project(input, [frame]);
        Assert.Equal("b", result[^2].ToolCallId);
        Assert.Equal(HarnessMessageKind.GoalGuidance, result[^1].Kind);
        Assert.Equal(frame.Id, result[^1].GoalDeliveryId);
        Assert.Equal(result.Select(m => m.Content), GoalGuidance.Project(result, [frame]).Select(m => m.Content));
        Assert.DoesNotContain(GoalGuidance.Project(input, [Frame(Guid.NewGuid(), "orphan")]), m => m.Kind == HarnessMessageKind.GoalGuidance);
    }

    [Fact]
    public void UserPrefixCarrierIsOnlyAProviderProjectionAndRetainsStatusAdjacency()
    {
        var id = Guid.NewGuid();
        var original = HarnessMessage.User("Keep the original request and media.").WithSource(id);
        var frame = Frame(id, "TASK_STATE") with { Before = true };
        var input = new[] { HarnessMessage.Instruction("policy"), HarnessMessage.RuntimeInstruction("runtime status"), original };
        var prepared = GoalGuidance.Project(input, [frame]);
        HarnessTranscript.Validate(prepared);
        Assert.Equal(HarnessMessageKind.RuntimeInstruction, prepared[^2].Kind);
        Assert.Same(original, prepared[^1]);
        var plain = GoalGuidance.ForProvider([GoalGuidance.Message(frame), original]);
        Assert.Equal("TASK_STATE\n\nKeep the original request and media.", Assert.Single(plain).Content);
        Assert.Equal("Keep the original request and media.", original.Content);
        Assert.Throws<InvalidOperationException>(() => HarnessTranscript.Validate([
            original, HarnessMessage.Assistant(null, [new("call", "exec", "{}")]),
            GoalGuidance.Message(frame), HarnessMessage.ToolResult("call", "result")]));
    }

    [Fact]
    public void ManagedGuidanceNeverEntersConversationSummaryButUserQuotationsRemain()
    {
        var source = new RecentConversationSummarySource([
            HarnessMessage.User("User literally wrote [Harness goal update]."),
            HarnessMessage.GoalGuidance("PRIVATE_FULL", true),
            HarnessMessage.Assistant(null, [new("call", "exec", "{}")]), HarnessMessage.ToolResult("call", "ACTUAL_EVIDENCE"),
            HarnessMessage.GoalGuidance("PRIVATE_DELTA")]);
        var result = string.Join("\n", ProviderCompactionService.BuildRecentConversationMessages(source, 8192).Select(m => m.Content));
        Assert.DoesNotContain("PRIVATE_FULL", result);
        Assert.DoesNotContain("PRIVATE_DELTA", result);
        Assert.Contains("User literally wrote", result);
        Assert.Contains("ACTUAL_EVIDENCE", result);
    }

    [Fact]
    public void AdoptedReplacementUsesOneLatestSnapshotWhileBeforeCountsAllRetainedFrames()
    {
        var user = HarnessMessage.User("task").WithSource(Guid.NewGuid());
        var frames = new[] { Frame(user.SourceMessageId!.Value, "old full") with { Before = true }, Frame(user.SourceMessageId.Value, "old progress") };
        var latest = GoalLedgerProjection.From(Ledger("Newest established finding, still awaiting approval."), 3);
        var before = GoalGuidance.Current([user], frames, latest);
        Assert.Equal(2, before.Count(m => m.Kind == HarnessMessageKind.GoalGuidance));
        var after = GoalGuidance.WithSnapshot(before, latest);
        Assert.Contains("Newest established finding", Assert.Single(after, m => m.Kind == HarnessMessageKind.GoalGuidance).Content);
        Assert.Same(user, Assert.Single(after, m => m.Kind == HarnessMessageKind.User));
        Assert.DoesNotContain(after, m => m.Content == "old progress");
    }

    [Fact]
    public void NativeStartUsesOneUserInputAndRebuildDoesNotExecuteHistoricalEffects()
    {
        var user = HarnessMessage.User("real input");
        var resumed = CodexMessageTranslator.Translate([HarnessMessage.GoalGuidance("current state"), user], true);
        Assert.Equal("current state\n\nreal input", resumed.UserText);
        Assert.Empty(resumed.HistoryItems);
        var checkpoint = CodexMessageTranslator.Translate([HarnessMessage.Instruction("policy"), user,
            HarnessMessage.Assistant(null, [new("done", "exec", "{}")]), HarnessMessage.ToolResult("done", "completed effect"),
            HarnessMessage.GoalGuidance("latest state")], false, contextCheckpointResume: true);
        Assert.Equal(CodexMessageTranslator.ContextCheckpointResumeInput, checkpoint.UserText);
        Assert.Contains(checkpoint.HistoryItems, item => item.GetRawText().Contains("completed effect", StringComparison.Ordinal));
        Assert.Equal("real input", user.Content);
    }

    [Fact]
    public void PendingPersistenceIsNotAnAcknowledgementAndByteAccountingIsExplicit()
    {
        var frame = Frame(Guid.NewGuid(), "café 😀");
        var state = new GoalGuidanceState(Guid.NewGuid(), "key", 0) { Unit = "utf8_bytes", Pending = new(frame, Ledger()) };
        var parsed = GoalGuidanceStore.Parse(JsonSerializer.Serialize(state, GoalGuidance.Json));
        var status = GoalGuidanceStore.Status(parsed);
        Assert.Null(status.DeliveredRevision);
        Assert.Equal(Encoding.UTF8.GetByteCount(frame.Content), status.RetainedBytes);
        Assert.Equal("utf8_bytes", status.Unit);
        Assert.Throws<GoalGuidanceChangedException>(() => GoalGuidanceStore.Validate(state with { Frames = [frame] }));
    }

    [Fact]
    public void NativeSafetyAdmissionNeverInventsMissingOccupancyOrForgetsRetainedAdditions()
    {
        var reported = new ContextRequestMeasurement(1, DateTimeOffset.UtcNow, 100, 200,
            "tokens", null, false, IsProviderReported: true);
        Assert.False(GoalGuidance.FitsNativeInput(null, 0, "new state", 16));
        Assert.False(GoalGuidance.FitsNativeInput(reported with { IsProviderReported = false }, 0, "new state", 16));
        Assert.True(GoalGuidance.FitsNativeInput(reported, 10, "new state", 16));
        Assert.False(GoalGuidance.FitsNativeInput(reported, 80, "new state", 16));
        Assert.False(GoalGuidance.FitsNativeInput(reported with { PromptUsage = long.MaxValue - 1, MaximumUsage = long.MaxValue }, 0, "new state", 16));
        Assert.True(GoalGuidance.FitsNativeInput(reported with { MaximumUsage = long.MaxValue }, 262144, "new state", 4096));
        Assert.False(GoalGuidance.FitsNativeInput(reported with { PromptUsage = -1 }, 0, "state", 0));
        Assert.False(GoalGuidance.FitsNativeInput(reported, -1, "state", 0));
        Assert.False(GoalGuidance.FitsNativeInput(reported, 0, "state", -1));
    }

    [Fact]
    public void AcknowledgedDeltaRetainsOmittedKnowledgeForLaterTerminalTransitions()
    {
        var before = Ledger();
        var otherId = Guid.NewGuid();
        var other = before.Goals[0] with
        {
            Id = otherId,
            GoalRef = "g3",
            Outcome = "Verify another part",
            Details = [new("progress", "Independent checks remain pending.") { Id = Guid.NewGuid(), DetailRef = "d4" }]
        };
        var bounded = before with
        {
            Goals = [other],
            PrimaryGoalId = otherId,
            Focus = "Verify another part",
            HistoryAvailable = true,
            OmittedGoalCount = 1
        };
        var notice = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, bounded));
        Assert.Contains("g3", notice.Content);
        var acknowledged = GoalGuidance.AfterDelivery(before, bounded, []);
        Assert.Equal(2, acknowledged.Goals.Count);
        Assert.Contains(acknowledged.Goals, goal => goal.Id == Node && goal.State == "active");
        Assert.Single(bounded.Goals);
        Assert.Single(before.Goals);
        Assert.Null(GoalGuidance.Compare(acknowledged, bounded, previousViewGoalIds: [otherId]));
        var terminal = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(acknowledged, bounded,
            [new(Node, "cancelled")], previousViewGoalIds: [otherId]));
        Assert.Contains("g1 now has canonical state [cancelled]", terminal.Content);
        var terminalAcknowledged = GoalGuidance.AfterDelivery(acknowledged, bounded, [new(Node, "cancelled")]);
        Assert.Equal("cancelled", terminalAcknowledged.Goals.Single(goal => goal.Id == Node).State);
        Assert.Null(GoalGuidance.Compare(terminalAcknowledged, bounded,
            [new(Node, "cancelled")], previousViewGoalIds: [otherId]));
    }

    [Fact]
    public void ReintroducedNodeGetsItsCompleteCurrentSectionNotJustAChangedFragment()
    {
        var initial = Ledger();
        var oldConstraint = new GoalLedgerDetail("constraint", "An explicitly withdrawn restriction.")
        { Id = Guid.NewGuid(), DetailRef = "d8" };
        var before = initial with
        {
            Goals = [initial.Goals[0] with
            { Details = [.. initial.Goals[0].Details, oldConstraint] }]
        };
        var added = before.Goals[0] with { Id = Guid.NewGuid(), GoalRef = "g5", Details = [] };
        var limited = before with { Goals = [added], PrimaryGoalId = added.Id, Focus = "Continue the selected task" };
        var known = GoalGuidance.AfterDelivery(before, limited, []);
        var constraint = new GoalLedgerDetail("constraint", "Never deploy without approval.")
        { Id = Guid.NewGuid(), DetailRef = "d6" };
        var currentNode = before.Goals[0] with { Details = [initial.Goals[0].Details[0], constraint] };
        var current = limited with { Goals = [added, currentNode] };
        var change = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(known, current,
            previousViewGoalIds: [added.Id!.Value]));
        Assert.True(change.Critical);
        Assert.Contains("g1 [active] Verify without deploying", change.Content);
        Assert.Contains("Targeted tests pass; live verification is pending.", change.Content);
        Assert.Contains("Never deploy without approval.", change.Content);
        Assert.Contains("Withdrawn detail: d8 (constraint)", change.Content);
        var snapshot = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(known, current,
            forceSnapshot: true, previousViewGoalIds: [added.Id!.Value]));
        Assert.True(snapshot.Snapshot);
        Assert.Contains("Withdrawn detail: d8 (constraint)", snapshot.Content);
        Assert.DoesNotContain("An explicitly withdrawn restriction.", snapshot.Content);
        var next = GoalGuidance.AfterDelivery(known, current, []);
        Assert.Equal(2, next.Goals.Count);
        Assert.Null(GoalGuidance.Compare(next, current, previousViewGoalIds: [added.Id!.Value, Node]));
    }

    [Fact]
    public void ReconciliationDoesNotImportAnotherScopeOrOverrideAVisibleCurrentState()
    {
        var before = Ledger();
        var different = before with { ScopeId = Guid.NewGuid(), Goals = [] };
        Assert.Same(different, GoalGuidance.AfterDelivery(before, different, [new(Node, "cancelled")]));
        Assert.Same(before, GoalGuidance.AfterDelivery(null, before, []));
        var current = before with { Goals = [before.Goals[0] with { Outcome = "Current canonical wording" }] };
        var merged = GoalGuidance.AfterDelivery(before, current, [new(Node, "cancelled")]);
        Assert.Equal("active", Assert.Single(merged.Goals).State);
        Assert.Equal("Current canonical wording", merged.Goals[0].Outcome);
    }

    [Fact]
    public void LegacyDeliveryRecordsRemainReadableAndNewViewMetadataIsValidated()
    {
        var state = new GoalGuidanceState(Guid.NewGuid(), "key", 0) { Delivered = Ledger() };
        var parsed = GoalGuidanceStore.Parse(JsonSerializer.Serialize(state, GoalGuidance.Json));
        Assert.Null(parsed.DeliveredViewGoalIds);
        var valid = state with { DeliveredViewGoalIds = [Node] };
        Assert.Equal(new[] { Node }, GoalGuidanceStore.Parse(JsonSerializer.Serialize(valid, GoalGuidance.Json)).DeliveredViewGoalIds);
        foreach (var invalid in new[] { new[] { Node, Node }, new[] { Guid.Empty }, new[] { Guid.NewGuid() } })
            Assert.Throws<GoalGuidanceChangedException>(() => GoalGuidanceStore.Parse(
                JsonSerializer.Serialize(state with { DeliveredViewGoalIds = invalid }, GoalGuidance.Json)));
        foreach (var goals in new IReadOnlyList<GoalLedgerGoal>?[] { null, [null!] })
            Assert.Throws<GoalGuidanceChangedException>(() => GoalGuidanceStore.Parse(JsonSerializer.Serialize(
                state with { Delivered = Ledger() with { Goals = goals! }, DeliveredViewGoalIds = [Node] }, GoalGuidance.Json)));
        var pending = new GoalGuidancePending(Frame(Guid.NewGuid(), "proposal"), Ledger())
        { ViewGoalIds = [Guid.NewGuid()] };
        Assert.Throws<GoalGuidanceChangedException>(() => GoalGuidanceStore.Parse(
            JsonSerializer.Serialize(state with { Pending = pending }, GoalGuidance.Json)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FocusChangeDoesNotRepeatTheSelectedGoalsChangedRows(bool changeOutcome)
    {
        var before = Ledger();
        var progress = new GoalLedgerDetail("progress", "Old progress awaiting verification.")
        { Id = Guid.NewGuid(), DetailRef = "d4" };
        var restriction = new GoalLedgerDetail("constraint", "Keep deployment disabled pending approval.")
        { Id = Guid.NewGuid(), DetailRef = "d5" };
        var second = new GoalLedgerGoal("Verify the second subsystem", "active", [progress, restriction])
        { Id = Guid.NewGuid(), GoalRef = "g3" };
        before = before with { Goals = [before.Goals[0], second] };
        var current = second with
        {
            Outcome = changeOutcome ? "Verify the adjusted subsystem" : second.Outcome,
            Details = [progress with { Text = "Targeted verification passed; live checks remain pending." }, restriction]
        };
        var after = before with { Goals = [before.Goals[0], current], PrimaryGoalId = second.Id, Focus = "Verify the next subsystem" };
        var change = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, after));
        Assert.True(change.Critical);
        Assert.False(change.Snapshot);
        Assert.Equal(1, change.Content.Split(current.Outcome, StringSplitOptions.None).Length - 1);
        Assert.Equal(1, change.Content.Split(current.Details[0].Text, StringSplitOptions.None).Length - 1);
        Assert.Equal(1, change.Content.Split(restriction.Text, StringSplitOptions.None).Length - 1);
        Assert.Contains("Primary goal: g3", change.Content);
        Assert.DoesNotContain(progress.Text, change.Content);
    }

    [Fact]
    public void FullyRenderedFocusStillIncludesExplicitWithdrawalFromAnOlderView()
    {
        var before = Ledger();
        var oldRestriction = new GoalLedgerDetail("constraint", "Withdrawn obsolete limitation")
        { Id = Guid.NewGuid(), DetailRef = "d6" };
        var selected = new GoalLedgerGoal("Independent verification", "active", [oldRestriction])
        { Id = Guid.NewGuid(), GoalRef = "g5" };
        before = before with { Goals = [before.Goals[0], selected] };
        var after = before with
        {
            Goals = [before.Goals[0], selected with { Details = [] }],
            PrimaryGoalId = selected.Id,
            Focus = "Verify the independent work"
        };
        var change = Assert.IsType<GoalGuidanceChange>(GoalGuidance.Compare(before, after, previousViewGoalIds: [Node]));
        Assert.True(change.Critical);
        Assert.Contains("Withdrawn detail: d6 (constraint)", change.Content);
        Assert.Equal(1, change.Content.Split(selected.Outcome, StringSplitOptions.None).Length - 1);
        Assert.Equal(1, change.Content.Split("Withdrawn detail: d6", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain(oldRestriction.Text, change.Content);
    }

    [Fact]
    public async Task GoalPreparationRetriesAnUnavailableAttemptOnceWithinItsOwnBudget()
    {
        var token = TestContext.Current.CancellationToken;
        TimeSpan[] budgets = [TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(30)];
        var attempts = 0;
        var unavailable = new List<(TimeSpan Budget, Exception Error)>();
        void Unavailable(TimeSpan budget, Exception error) => unavailable.Add((budget, error));

        // The first attempt outlives its own deadline; the retry answers.
        var session = await RunWorker.AttemptGoalPreparationAsync(budgets, async deadline =>
        {
            if (++attempts == 1) await Task.Delay(Timeout.Infinite, deadline);
            return "session";
        }, Unavailable, token);
        Assert.Equal("session", session);
        Assert.Equal(2, attempts);
        var timedOut = Assert.Single(unavailable);
        Assert.Equal(budgets[0], timedOut.Budget);
        Assert.IsAssignableFrom<OperationCanceledException>(timedOut.Error);

        // Every budget unavailable: the optional guidance is omitted.
        attempts = 0;
        unavailable.Clear();
        Assert.Null(await RunWorker.AttemptGoalPreparationAsync<string>(budgets, _ =>
        {
            attempts++;
            return Task.FromException<string>(new TimeoutException());
        }, Unavailable, token));
        Assert.Equal(2, attempts);
        Assert.Equal(budgets, unavailable.Select(item => item.Budget));

        // Unexpected failures and caller cancellation propagate without a retry.
        attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunWorker.AttemptGoalPreparationAsync<string>(budgets, _ =>
        {
            attempts++;
            return Task.FromException<string>(new InvalidOperationException("defect"));
        }, Unavailable, token));
        Assert.Equal(1, attempts);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWorker.AttemptGoalPreparationAsync<string>(budgets, deadline =>
        {
            attempts++;
            return Task.FromCanceled<string>(deadline);
        }, Unavailable, cancelled.Token));
        Assert.Equal(1, attempts);
        Assert.Equal(2, unavailable.Count);
    }

    internal static GoalGuidanceFrame Frame(Guid anchor, string text) =>
        new(Guid.NewGuid(), anchor, false, text, false, false, 1, "tokens", 1, DateTimeOffset.UtcNow);
}
