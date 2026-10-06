using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalGuidanceStoreTests
{
    [PostgreSqlFact]
    public async Task ExactGuidanceQuotaCountsBothCarriersWithTheSelectedTemplateControls()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session(effort: "high");
        await f.Deliver(session);
        Assert.Equal(2, f.Metrics.Options.Count);
        Assert.All(f.Metrics.Options, options => Assert.Equal("high", options.ReasoningEffort));
        var critical = (await f.Stored())!.Frames.Single();
        Assert.True(critical.Cost >= 30);
        f.Clock.Advance(GoalGuidance.ProgressInterval);
        await f.Progress("Verification passed without deployment.");
        await f.Deliver(session);
        Assert.Equal(4, f.Metrics.Options.Count); // A post-assistant carrier needs its own baseline.
        Assert.All(f.Metrics.Options, options => Assert.Equal("high", options.ReasoningEffort));
        Assert.True((await f.Stored())!.RoutineUsed >= 30);
        f.Clock.Advance(GoalGuidance.ProgressInterval);
        await f.Progress("Additional verification passed without deployment.");
        await f.Deliver(session);
        Assert.Equal(5, f.Metrics.Options.Count); // Same placement/mode reuses that baseline.
        Assert.All(f.Metrics.Options, options => Assert.Equal("high", options.ReasoningEffort));
    }

    [PostgreSqlFact]
    public async Task CombinedOfferRejectedBeforeWriteCannotAcknowledgeItsPreparedGoalLater()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var input = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        await session.SubmitAsync(input, f.Token);
        Assert.NotNull((await f.Stored())!.Pending);
        await session.AbandonUnsentAsync(f.Token);
        await session.AcceptAsync(f.Token);
        var stored = (await f.Stored())!;
        Assert.Null(stored.Pending);
        Assert.Null(stored.DeliveredRevision);
        Assert.Empty(stored.Frames);
    }

    [PostgreSqlFact]
    public async Task SnapshotIsNotADeliveryUntilTheActualInputIsAcknowledged()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var prepared = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        Assert.Single(prepared, message => message.PendingGoalGuidance);
        Assert.Null((await f.Stored())!.DeliveredRevision);
        await session.SubmitAsync(prepared, f.Token);
        Assert.NotNull((await f.Stored())!.Pending);
        Assert.Null((await f.Stored())!.DeliveredRevision);
        await session.AcceptAsync(f.Token);
        var accepted = (await f.Stored())!;
        Assert.Equal(1, accepted.DeliveredRevision);
        Assert.Single(accepted.Frames);
        Assert.Null(accepted.Pending);
        var count = f.Metrics.Calls;
        Assert.DoesNotContain(await session.PrepareAsync(prepared, false, false, true, f.Token), message => message.PendingGoalGuidance);
        Assert.Equal(count, f.Metrics.Calls);
        Assert.Equal(0, (await f.Stored())!.RoutineUsed);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM messages WHERE conversation_id=@conversation"));
    }

    [PostgreSqlFact]
    public async Task ProgressIsCoalescedBeforeCountingAndStopsAtTheOrdinaryAllowance()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        await f.Deliver(session);
        await f.Progress("First tests pass; live verification is pending.");
        await f.Deliver(session);
        Assert.Equal(2, (await f.Stored())!.Frames.Length);
        var counts = f.Metrics.Calls;
        await f.Progress("More tests pass; live verification is pending.");
        f.Clock.Advance(TimeSpan.FromSeconds(59));
        Assert.DoesNotContain(await session.PrepareAsync(f.Messages, false, false, true, f.Token), message => message.PendingGoalGuidance);
        Assert.Equal("progress_cooldown", session.Status.Status);
        Assert.Equal(counts, f.Metrics.Calls);
        await f.Progress("Final tests pass; deployment remains unauthorized.");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        var newest = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        var notice = Assert.Single(newest, message => message.PendingGoalGuidance);
        Assert.Contains("Final tests pass", notice.Content);
        Assert.DoesNotContain("More tests pass", notice.Content);
        await session.SubmitAsync(newest, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal(3, (await f.Stored())!.Frames.Length);
    }

    [PostgreSqlFact]
    public async Task CriticalRestrictionsBypassExhaustedRoutineBudgetWithoutRenewingIt()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session(); await f.Deliver(session);
        var loaded = await f.Load();
        await f.Store.SaveAsync(f.Owner.Id, f.Run, f.Scope, loaded.Epoch, loaded.Version,
            loaded.State! with { RoutineUsed = GoalGuidance.RoutineAllowance, LastProgressAt = f.Clock.GetUtcNow() }, null, f.Token);
        session = await f.Session();
        await f.Progress("Routine progress remains current.");
        var count = f.Metrics.Calls;
        Assert.DoesNotContain(await session.PrepareAsync(f.Messages, false, false, true, f.Token), message => message.PendingGoalGuidance);
        Assert.Equal(count, f.Metrics.Calls);
        await f.AddConstraint("Do not deploy without explicit permission.");
        var request = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        Assert.Contains("Do not deploy", Assert.Single(request, message => message.PendingGoalGuidance).Content);
        await session.SubmitAsync(request, f.Token); await session.AcceptAsync(f.Token);
        Assert.Equal(GoalGuidance.RoutineAllowance, (await f.Stored())!.RoutineUsed);
    }

    [PostgreSqlFact]
    public async Task ObservationAttemptsDoNotBecomeNewSemanticDeliveryRevisions()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session(); await f.Deliver(session);
        var before = (await f.Stored())!; var counted = f.Metrics.Calls;
        await f.NoChange();
        var current = (await f.Load()).Current!;
        Assert.True(current.ObservationRevision > before.DeliveredRevision!.Value);
        Assert.Equal(before.DeliveredRevision, current.SemanticRevision);
        Assert.DoesNotContain(await session.PrepareAsync(f.Messages, false, false, true, f.Token), message => message.PendingGoalGuidance);
        Assert.Single((await f.Stored())!.Frames);
        Assert.Equal(counted, f.Metrics.Calls);
    }

    [PostgreSqlFact]
    public async Task NativeThinkingChangeKeepsTheAcknowledgedThreadAndGuidanceQuota()
    {
        await using var f = await Fixture.Create();
        var first = await f.Session(native: true, effort: "medium");
        await f.Deliver(first, "thread-goals");
        var before = (await f.Stored())!;
        var resumed = await f.Session(native: true, effort: "high", continuation: "thread-goals");
        Assert.DoesNotContain(await resumed.PrepareAsync(f.Messages, false, true, true, f.Token), message => message.Kind == HarnessMessageKind.GoalGuidance);
        Assert.Equal(before.WindowId.ToString(), resumed.Status.WindowId);
        Assert.Equal("utf8_bytes", resumed.Status.Unit);
        var differentThread = await f.Session(native: true, continuation: "another-thread");
        var rebuilt = await differentThread.PrepareAsync(f.Messages, false, true, true, f.Token);
        Assert.Single(rebuilt, message => message.PendingGoalGuidance);
        Assert.NotEqual(before.WindowId.ToString(), differentThread.Status.WindowId);
    }

    [PostgreSqlFact]
    public async Task OpaqueCompactionReconcilesWithoutPretendingToDeleteOldGuidanceOrResetItsAllowance()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session(native: true);
        await f.Deliver(session, "thread-goals");
        await f.Progress("Targeted checks complete; deployment remains unauthorized.");
        await f.Deliver(session, "thread-goals");
        var before = (await f.Stored())!;
        await session.NativeCompactedAsync(f.Token);
        var unknown = (await f.Stored())!;
        Assert.True(unknown.RetentionUnknown); Assert.True(unknown.NeedsSnapshot);
        Assert.Equal(before.RoutineUsed, unknown.RoutineUsed);
        Assert.Equal(before.Frames.Length, unknown.Frames.Length);
        var input = await session.PrepareAsync(f.Messages, false, true, true, f.Token, midTurn: true);
        Assert.Contains("[Harness goal ledger]", Assert.Single(input, message => message.PendingGoalGuidance).Content);
        await session.SubmitAsync(input, f.Token); await session.AcceptAsync(f.Token);
        var after = (await f.Stored())!;
        Assert.False(after.NeedsSnapshot);
        Assert.True(after.RetentionUnknown);
        Assert.Equal(before.RoutineUsed, after.RoutineUsed);
        Assert.Equal(before.Frames.Length + 1, after.Frames.Length);
    }

    [PostgreSqlFact]
    public async Task UncertainDeliveryNeverAdvancesTheDiffBaselineOrRetriesWithinThatInvocation()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var input = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        await session.SubmitAsync(input, f.Token); await session.UnknownAsync(f.Token);
        var unknown = (await f.Stored())!;
        Assert.Null(unknown.DeliveredRevision);
        Assert.True(unknown.NeedsSnapshot); Assert.Single(unknown.Frames);
        Assert.DoesNotContain(await session.PrepareAsync(f.Messages, false, false, true, f.Token), message => message.PendingGoalGuidance);
        var newInvocation = await f.Session();
        Assert.Single(await newInvocation.PrepareAsync(f.Messages, false, false, true, f.Token), message => message.PendingGoalGuidance);
    }

    [PostgreSqlFact]
    public async Task FinalAdmissionCanOmitAProposalWithoutRepeatedCountsOrFalseAcknowledgement()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        _ = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        await session.SubmitAsync(f.Messages, f.Token); // actual input dropped the candidate
        await session.AcceptAsync(f.Token);
        var count = f.Metrics.Calls;
        Assert.Null((await f.Stored())!.DeliveredRevision);
        Assert.Equal("admission_deferred", session.Status.Status);
        Assert.DoesNotContain(await session.PrepareAsync(f.Messages, false, false, true, f.Token), message => message.PendingGoalGuidance);
        Assert.Equal(count, f.Metrics.Calls);
    }

    [PostgreSqlFact]
    public async Task StaleGoalProposalCannotReplaceNewerState()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var request = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        await f.Progress("Evidence now records a different finding.");
        await Assert.ThrowsAsync<GoalGuidanceChangedException>(() => session.SubmitAsync(request, f.Token));
        await session.AcceptAsync(f.Token);
        Assert.Null((await f.Stored())!.DeliveredRevision);
        Assert.Contains("different finding", (await f.Load()).Current!.Ledger.Goals[0].Details[0].Text);
    }

    [PostgreSqlFact]
    public async Task SourceCorrectionPurgesGuidanceAndOwnerIsolationRemainsEnforced()
    {
        await using var f = await Fixture.Create();
        await f.Deliver(await f.Session());
        await using (var connection = await f.Open())
            Assert.Null(await GoalGuidanceStore.ReadAsync(connection, null, Guid.NewGuid(), f.Scope, f.Token));
        await f.Sql("UPDATE messages SET content='Correction: the initial claim is withdrawn.' WHERE id=@initial");
        Assert.Null(await f.Stored());
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM goal_guidance_contexts WHERE scope_id=@scope"));
    }

    [PostgreSqlFact]
    public async Task AdoptedContextReplacementHasOneSnapshotAndAFreshWindow()
    {
        await using var f = await Fixture.Create();
        var old = await f.Session(); await f.Deliver(old);
        await f.Progress("Testing is complete; release is still pending."); await f.Deliver(old);
        var before = (await f.Stored())!;
        var newCompaction = Guid.NewGuid();
        var fresh = await f.Session(compaction: newCompaction);
        var input = await fresh.PrepareAsync(f.Messages, true, false, true, f.Token);
        var snapshot = Assert.Single(input, message => message.Kind == HarnessMessageKind.GoalGuidance);
        Assert.True(snapshot.GoalSystemRole);
        Assert.Contains("release is still pending", snapshot.Content);
        await fresh.SubmitAsync(input, f.Token); await fresh.AcceptAsync(f.Token);
        var after = (await f.Stored())!;
        Assert.NotEqual(before.WindowId, after.WindowId);
        Assert.Equal(0, after.RoutineUsed);
        Assert.Single(after.Frames);
    }

    [PostgreSqlFact]
    public async Task ACancelledPreviouslyDeliveredGoalIsNotLostWhenTheBoundedViewDropsIt()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session(); await f.Deliver(session);
        var evidence = await f.Evidence("Cancel the old goal; the remaining historical goals are complete.");
        var operations = new List<object> { f.Operation(evidence, "set_state", ("goalRef", "g1"), ("state", "cancelled")) };
        for (var i = 0; i < 10; i++) operations.Add(f.Operation(evidence, "add_goal", ("newRef", "new:closed" + i),
            ("parentRef", null), ("outcome", "Historical completed work " + i), ("state", "satisfied"), ("origin", "user_explicit")));
        await f.Apply(operations.ToArray()); await f.NoChange();
        var latest = await f.Load();
        var oldId = (await f.Stored())!.Delivered!.Goals[0].Id;
        Assert.DoesNotContain(latest.Current!.Ledger.Goals, goal => goal.Id == oldId);
        Assert.Contains(latest.Current.TerminalStates, goal => goal.Id == oldId && goal.State == "cancelled");
        var request = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        Assert.Contains("g1 now has canonical state [cancelled]", Assert.Single(request, message => message.PendingGoalGuidance).Content);
        // Acknowledgement must retain the terminal knowledge, even though the
        // current bounded projection no longer contains this goal.
        await session.SubmitAsync(request, f.Token);
        await session.AcceptAsync(f.Token);
        var after = (await f.Stored())!;
        Assert.Contains(after.Delivered!.Goals, goal => goal.Id == oldId && goal.State == "cancelled");
        Assert.DoesNotContain(oldId!.Value, after.DeliveredViewGoalIds!);
        var count = f.Metrics.Calls;
        await f.NoChange();
        Assert.DoesNotContain(await session.PrepareAsync(f.Messages, false, false, true, f.Token),
            message => message.PendingGoalGuidance);
        Assert.Equal(count, f.Metrics.Calls);
        Assert.Equal(after.DeliveredRevision, (await f.Stored())!.DeliveredRevision);
    }

    [PostgreSqlFact]
    public async Task MissingHistoricalAnchorsRequireFreshStateWithoutResettingProgressQuota()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        await f.Deliver(session);
        await f.Progress("Targeted checks passed; broader verification remains pending.");
        await f.Deliver(session);
        var before = (await f.Stored())!;
        await f.NoChange();
        // Model the canonical history remaining after legitimate retention.
        // The newly admitted input is still present and source-identified.
        var remaining = new[] { f.Messages[0], f.Messages[^1] };
        var request = await session.PrepareAsync(remaining, false, false, true, f.Token);
        Assert.Single(request, message => message.PendingGoalGuidance);
        await session.SubmitAsync(request, f.Token);
        await session.AcceptAsync(f.Token);
        var after = (await f.Stored())!;
        Assert.Single(after.Frames);
        Assert.Equal(before.RoutineUsed, after.RoutineUsed);
        Assert.Equal(before.WindowId, after.WindowId);
        Assert.False(after.NeedsSnapshot);
    }

    [PostgreSqlFact]
    public async Task EpochInvalidationWinningTheScopeLockCannotBeFollowedByAStaleDeliveryWrite()
    {
        await using var f = await Fixture.Create();
        await f.Deliver(await f.Session());
        var before = await f.Load();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        Task<long>? pendingWrite = null;
        try
        {
            await using var writer = new NpgsqlConnection(f.ConnectionString);
            await writer.OpenAsync(deadline.Token);
            await using (var change = await writer.BeginTransactionAsync(deadline.Token))
            {
                await using (var invalidate = new NpgsqlCommand(
                    "UPDATE execution_scopes SET evidence_epoch=evidence_epoch+1 WHERE id=@scope", writer, change))
                {
                    invalidate.Parameters.AddWithValue("scope", f.Scope);
                    Assert.Equal(1, await invalidate.ExecuteNonQueryAsync(deadline.Token));
                }
                pendingWrite = f.Store.SaveAsync(f.Owner.Id, f.Run, f.Scope, before.Epoch,
                    before.Version, before.State! with { Status = "submitted" }, before.Current!.SemanticRevision, deadline.Token);
                await using (var monitor = new NpgsqlConnection(f.ConnectionString))
                {
                    await monitor.OpenAsync(deadline.Token);
                    await using var blocked = new NpgsqlCommand(
                        "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE @writer=ANY(pg_blocking_pids(pid)))", monitor);
                    blocked.Parameters.AddWithValue("writer", writer.ProcessID);
                    while (await blocked.ExecuteScalarAsync(deadline.Token) is not true)
                        await Task.Delay(10, deadline.Token);
                }
                Assert.False(pendingWrite.IsCompleted);
                await change.CommitAsync(deadline.Token);
            }
            await Assert.ThrowsAsync<GoalGuidanceChangedException>(() => pendingWrite!);
            Assert.Null(await f.Stored());
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM goal_guidance_contexts WHERE scope_id=@scope"));
        }
        finally
        {
            await deadline.CancelAsync();
            if (pendingWrite is not null)
            {
                try { await pendingWrite; }
                catch (Exception) { /* Observe pending work without masking the main assertion or database failure. */ }
            }
        }
    }

    [PostgreSqlFact]
    public async Task ReleasedVisualInputLetsTheSameDeferredNoticeReachFinalAdmissionAgain()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var image = new HarnessImageInput("data:image/png;base64," + new string('A', 1024));
        var call = HarnessMessage.Assistant(null, [new("preview", "media_view", "{}")]);
        var withImage = f.Messages.Concat(new[] { call, HarnessMessage.ToolResult("preview", "Task preview", image) }).ToList();
        var withoutImage = f.Messages.Concat(new[] { call, HarnessMessage.ToolResult("preview", "Task preview") }).ToList();
        var initial = await session.PrepareAsync(withImage, false, false, true, f.Token);
        Assert.Single(initial, message => message.PendingGoalGuidance);
        await session.SubmitAsync(withImage, f.Token); // optional input lost exact admission
        await session.AcceptAsync(f.Token);
        var counts = f.Metrics.Calls;
        Assert.DoesNotContain(await session.PrepareAsync(withImage, false, false, true, f.Token),
            message => message.PendingGoalGuidance);
        Assert.Equal(counts, f.Metrics.Calls);
        // The real task is the same, but the ephemeral media is no longer part
        // of the next request. Permit existing exact admission to decide again.
        var reconsidered = await session.PrepareAsync(withoutImage, false, false, true, f.Token);
        Assert.Single(reconsidered, message => message.PendingGoalGuidance);
        await session.SubmitAsync(reconsidered, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.NotNull((await f.Stored())!.DeliveredRevision);
        Assert.Single((await f.Stored())!.Frames);
    }

    [PostgreSqlFact]
    public async Task CompactedToolArgumentsRestoreDeferredGoalAdmissionDespiteLongerResultText()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var larger = f.Messages.Concat(new[]
        {
            HarnessMessage.Assistant(null, [new HarnessToolCall("historical", "file_write",
                JsonSerializer.Serialize(new { content = new string('x', 4096) }))]),
            HarnessMessage.ToolResult("historical", "")
        }).ToList();
        Assert.Single(await session.PrepareAsync(larger, false, false, true, f.Token), message => message.PendingGoalGuidance);
        await session.SubmitAsync(larger, f.Token);
        Assert.DoesNotContain(await session.PrepareAsync(larger, false, false, true, f.Token), message => message.PendingGoalGuidance);
        var smaller = f.Messages.Concat(new[]
        {
            HarnessMessage.Assistant(null, [new HarnessToolCall("historical", "file_write", HarnessTranscript.SummaryDerivedArguments())]),
            HarnessMessage.ToolResult("historical", HarnessTranscript.SummaryResultContent("Wrote a historical file."))
        }).ToList();
        Assert.True(HarnessTranscript.MeasureUtf8(smaller) < HarnessTranscript.MeasureUtf8(larger));
        Assert.Single(await session.PrepareAsync(smaller, false, false, true, f.Token), message => message.PendingGoalGuidance);
        Assert.Null((await f.Stored())!.DeliveredRevision);
    }

    [PostgreSqlFact]
    public async Task AShorterInputCanRetryAdmissionButGrowingHistoryDoesNotRepeatTheAttempt()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var larger = f.Messages.ToList();
        larger[^1] = larger[^1].WithContent(larger[^1].Content + new string('x', 1000));
        _ = await session.PrepareAsync(larger, false, false, true, f.Token);
        await session.SubmitAsync(larger, f.Token);
        var counts = f.Metrics.Calls;
        var growing = larger.Append(HarnessMessage.Assistant("Additional non-compacting history.")).ToArray();
        Assert.DoesNotContain(await session.PrepareAsync(growing, false, false, true, f.Token),
            message => message.PendingGoalGuidance);
        Assert.Equal(counts, f.Metrics.Calls);
        var smaller = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        Assert.Single(smaller, message => message.PendingGoalGuidance);
        Assert.Null((await f.Stored())!.DeliveredRevision);
    }

    [PostgreSqlFact]
    public async Task ProgressNoticeCountingUsesTheActualProbedPostToolMessageShape()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        await f.Deliver(session);
        await f.Progress("Updated progress still needs a live check.");
        var seen = false;
        f.Metrics.Inspect = messages =>
        {
            Assert.Equal(HarnessMessageKind.User, messages[0].Kind);
            Assert.Equal(HarnessMessageKind.Assistant, messages[1].Kind);
            var call = Assert.Single(messages[1].ToolCalls);
            Assert.Equal(HarnessMessageKind.ToolResult, messages[2].Kind);
            Assert.Equal(call.CallId, messages[2].ToolCallId);
            if (messages.Count == 4)
            {
                Assert.Equal(HarnessMessageKind.GoalGuidance, messages[3].Kind);
                Assert.True(messages[3].GoalSystemRole);
                seen = true;
            }
        };
        var proposed = await session.PrepareAsync(f.Messages, true, false, true, f.Token);
        Assert.True(seen);
        Assert.Single(proposed, message => message.PendingGoalGuidance);
    }

    [PostgreSqlFact]
    public async Task PreparationFailureDoesNotRemoveEarlierAcknowledgedRequestGuidance()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var sent = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        var originallyPending = Assert.Single(sent, message => message.PendingGoalGuidance);
        await session.SubmitAsync(sent, f.Token);
        await session.AcceptAsync(f.Token);
        // Provider request objects stay immutable: the pending flag in the old
        // request cannot by itself authorize removing an acknowledged frame.
        Assert.True(originallyPending.PendingGoalGuidance);
        var stored = await f.Load();
        await f.Store.SaveAsync(f.Owner.Id, f.Run, f.Scope, stored.Epoch, stored.Version,
            stored.State! with { Status = "current" }, null, f.Token);
        await Assert.ThrowsAsync<GoalGuidanceChangedException>(() =>
            session.PrepareAsync(sent, false, false, true, f.Token));
        var fallback = session.RestoreRetainedInput(sent, nativeInputOnly: false);
        Assert.Equal(sent.Select(message => (message.Kind, message.Content, message.GoalDeliveryId)),
            fallback.Select(message => (message.Kind, message.Content, message.GoalDeliveryId)));
        Assert.DoesNotContain(fallback, message => message.PendingGoalGuidance);
        Assert.Equal((await f.Stored())!.DeliveredRevision!.Value.ToString(), session.Status.DeliveredRevision);
        Assert.Equal(sent.Select(message => (message.Kind, message.Content)),
            session.WithoutUnsubmittedInput(sent).Select(message => (message.Kind, message.Content)));
        HarnessTranscript.Validate(fallback);
    }

    [PostgreSqlFact]
    public async Task FailedReceiptWriteRetainsPossiblyReceivedBytesWithoutAdvancingTheBaseline()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var sent = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        await session.SubmitAsync(sent, f.Token);
        var submitted = await f.Load();
        Assert.NotNull(submitted.State!.Pending);
        // The provider may already have consumed this input. A competing
        // versioned write makes the acceptance audit deterministically fail.
        await f.Store.SaveAsync(f.Owner.Id, f.Run, f.Scope, submitted.Epoch, submitted.Version,
            submitted.State, null, f.Token);
        await Assert.ThrowsAsync<GoalGuidanceChangedException>(() => session.AcceptAsync(f.Token));
        var fallback = await session.PrepareAsync(sent, false, false, true, f.Token);
        Assert.Equal(sent.Select(message => (message.Kind, message.Content, message.GoalDeliveryId)),
            fallback.Select(message => (message.Kind, message.Content, message.GoalDeliveryId)));
        Assert.Single(fallback, message => message.Kind == HarnessMessageKind.GoalGuidance);
        Assert.DoesNotContain(fallback, message => message.PendingGoalGuidance);
        Assert.Null(session.Status.DeliveredRevision);
        Assert.Null((await f.Stored())!.DeliveredRevision);
        Assert.NotNull((await f.Stored())!.Pending);
        await session.UnknownAsync(f.Token); // stopped session must not claim a receipt
        Assert.Null((await f.Stored())!.DeliveredRevision);
        // Native resumed input must not replay the retained old frame merely
        // because the audit is unknown; its accounting remains in the session.
        Assert.DoesNotContain(session.RestoreRetainedInput(sent, nativeInputOnly: true),
            message => message.Kind == HarnessMessageKind.GoalGuidance);
        HarnessTranscript.Validate(fallback);
    }

    [PostgreSqlFact]
    public async Task AFailedNewAdmissionDropsOnlyTheNewNoticeAndPreservesPriorDelivery()
    {
        await using var f = await Fixture.Create();
        var session = await f.Session();
        var first = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        await session.SubmitAsync(first, f.Token);
        await session.AcceptAsync(f.Token);
        var acknowledged = (await f.Stored())!;
        await f.Progress("A new result still needs live verification.");
        var proposal = await session.PrepareAsync(f.Messages, false, false, true, f.Token);
        var pending = Assert.Single(proposal, message => message.PendingGoalGuidance);
        await f.Progress("A newer result supersedes that proposed update.");
        await Assert.ThrowsAsync<GoalGuidanceChangedException>(() => session.SubmitAsync(proposal, f.Token));
        var actual = session.WithoutUnsubmittedInput(proposal);
        Assert.DoesNotContain(actual, message => message.GoalDeliveryId == pending.GoalDeliveryId);
        Assert.Contains(actual, message => message.GoalDeliveryId == acknowledged.Frames[0].Id);
        Assert.Equal(proposal.Where(message => message.Kind != HarnessMessageKind.GoalGuidance),
            actual.Where(message => message.Kind != HarnessMessageKind.GoalGuidance));
        Assert.Null((await f.Stored())!.Pending);
        await session.AcceptAsync(f.Token);
        Assert.Equal(acknowledged.DeliveredRevision, (await f.Stored())!.DeliveredRevision);
        HarnessTranscript.Validate(actual);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string ConnectionString { get; init; }
        internal required CurrentUser Owner { get; init; }
        internal required ProviderConfig Provider { get; init; }
        internal required GoalLedgerStore Ledger { get; init; }
        internal GoalGuidanceStore Store => new(ConnectionString);
        internal Guid Agent { get; } = Guid.NewGuid();
        internal Guid Conversation { get; } = Guid.NewGuid();
        internal Guid Run { get; } = Guid.NewGuid();
        internal Guid Initial { get; } = Guid.NewGuid();
        internal Guid Scope { get; private set; }
        internal int Sequence { get; private set; }
        internal readonly Metrics Metrics = new();
        internal readonly Clock Clock = new();
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal List<HarnessMessage> Messages { get; } = [];

        internal static async Task<Fixture> Create()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var config = PostgresTestSupport.Configuration(cs, "goal-delivery-" + Guid.NewGuid().ToString("N"), "Goal delivery fixture");
            var owner = await DatabaseInitializer.InitializeAsync(config);
            try
            {
                var provider = await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
                Assert.NotNull(provider);
                var f = new Fixture { ConnectionString = cs, Owner = owner, Provider = provider, Ledger = new(config) };
                await f.Sql("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Guidance','Do authorized work only.');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id) VALUES(@conversation,@owner,@agent,'Guidance',@provider);
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(@initial,@owner,@conversation,@run,0,'user','Verify changes without deploying.');
                    """);
                f.Scope = Assert.IsType<Guid>(await f.Scalar("SELECT execution_scope_id FROM runs WHERE id=@run"));
                f.Messages.Add(HarnessMessage.Instruction("Do authorized work only."));
                f.Messages.Add(HarnessMessage.User("Verify changes without deploying.").WithSource(f.Initial));
                await f.Apply([
                    f.Operation(f.Initial, "add_goal", ("newRef", "new:task"), ("parentRef", null), ("outcome", "Verify changes"), ("state", "active"), ("origin", "user_explicit")),
                    f.Operation(f.Initial, "add_detail", ("newRef", "new:progress"), ("goalRef", "new:task"), ("kind", "progress"), ("text", "Implementation exists; verification is pending.")),
                    f.Operation(f.Initial, "set_focus", ("goalRef", "new:task"), ("explanation", "Verify changes."))]);
                return f;
            }
            catch { await PostgresTestSupport.DeleteUsers(cs, owner.Id); throw; }
        }

        internal Task<GoalGuidanceSession> Session(bool native = false, string? continuation = null, string? effort = null, Guid? compaction = null) =>
            GoalGuidanceSession.CreateAsync(ConnectionString, Owner.Id, Run, Provider, native ? null : Metrics,
                "Do authorized work only.", effort, compaction, native, continuation, native ? "account:fixture" : null,
                false, NullLogger.Instance, Token, Clock);
        internal async Task Deliver(GoalGuidanceSession session, string? nativeThread = null)
        {
            var input = await session.PrepareAsync(Messages, false, false, true, Token);
            Assert.Single(input, message => message.PendingGoalGuidance);
            await session.SubmitAsync(input, Token); await session.AcceptAsync(Token, nativeThread);
        }
        internal Task<GoalGuidanceLoad> Load() => Store.LoadAsync(Owner.Id, Run, Token);
        internal async Task<GoalGuidanceState?> Stored()
        { await using var connection = await Open(); return await GoalGuidanceStore.ReadAsync(connection, null, Owner.Id, Scope, Token); }
        internal async Task Progress(string text)
        { var id = await Evidence(text); await Apply([Operation(id, "revise_detail", ("detailRef", "d2"), ("text", text))]); }
        internal async Task AddConstraint(string text)
        { var id = await Evidence(text); await Apply([Operation(id, "add_detail", ("newRef", "new:restriction"), ("goalRef", "g1"), ("kind", "constraint"), ("text", text))]); }
        internal async Task NoChange() { _ = await Evidence("No additional goal changes."); await Apply([]); }
        internal async Task<Guid> Evidence(string text)
        {
            var id = Guid.NewGuid();
            await Sql("""
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@id,@owner,@conversation,@run,@sequence,'assistant',@text);
                """, ("id", id), ("sequence", ++Sequence), ("text", text));
            Messages.Add(HarnessMessage.Assistant(text).WithSource(id));
            return id;
        }
        internal async Task Apply(object[] operations)
        {
            var source = await Ledger.BeginAsync(Owner.Id, Conversation, Run, false, Provider, Token);
            await Ledger.ApplyAsync(source, Owner.Id, Conversation, JsonSerializer.Serialize(new { decision = "apply", operations }), null, Token);
        }
        internal Dictionary<string, object?> Operation(Guid evidence, string op, params (string Key, object? Value)[] values)
        {
            var operation = new Dictionary<string, object?> { ["op"] = op, ["evidenceRefs"] = new[] { evidence.ToString() }, ["reason"] = "Established by supplied evidence." };
            foreach (var (key, value) in values) operation[key] = value;
            return operation;
        }
        internal async Task<NpgsqlConnection> Open()
        { var connection = new NpgsqlConnection(ConnectionString); try { await connection.OpenAsync(Token); return connection; } catch { await connection.DisposeAsync(); throw; } }
        private NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Key, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            foreach (var (key, value) in new (string, object)[] { ("owner", Owner.Id), ("agent", Agent), ("conversation", Conversation), ("run", Run), ("initial", Initial), ("scope", Scope), ("provider", Provider.Id) }) command.Parameters.AddWithValue(key, value);
            foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
            return command;
        }
        internal async Task Sql(string sql, params (string Key, object Value)[] values)
        { await using var connection = await Open(); await using var command = Command(connection, sql, values); await command.ExecuteNonQueryAsync(Token); }
        internal async Task<object?> Scalar(string sql)
        { await using var connection = await Open(); await using var command = Command(connection, sql, []); return await command.ExecuteScalarAsync(Token); }
        public ValueTask DisposeAsync() => new(PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id));
    }
    private sealed class Metrics : IProviderPromptMetricsCapability
    {
        internal int Calls;
        internal List<HarnessPromptMeasurementOptions> Options { get; } = [];
        internal Action<IReadOnlyList<HarnessMessage>>? Inspect;
        public async Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools,
            HarnessPromptMeasurementOptions options, CancellationToken token)
        {
            Options.Add(options);
            var result = await CountPromptTokensAsync(provider, messages, choice, tools, token);
            return result + (options.ReasoningEffort == "high" && messages.Any(message => message.Kind == HarnessMessageKind.GoalGuidance) ? 30 : 0);
        }
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Calls++; Assert.Empty(tools); HarnessTranscript.Validate(messages); Inspect?.Invoke(messages); return Task.FromResult(10 + messages.Sum(m => Encoding.UTF8.GetByteCount(m.Content ?? "")) / 4); }
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) => throw new NotSupportedException();
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan amount) => now += amount;
    }
}
