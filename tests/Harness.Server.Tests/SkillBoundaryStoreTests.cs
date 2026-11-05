using Npgsql;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Reuses the existing owned-account/store fixture rather than inventing a
// second schema model. These cases need the real isolated PostgreSQL fixture.
public sealed partial class SkillEvidenceRegressionTests
{
    [PostgreSqlFact]
    public async Task BoundarySelectionFindsANewlyPublishedSkillWithoutANewUserOrGoalNotice()
    {
        await using var f = await Fixture.Create();
        var session = f.Session("boundary-publication");
        Assert.DoesNotContain(await session.PrepareAsync(f.Input, "zebra archive", f.Token), m => m.Skill is not null);
        var skill = await f.Publish(SkillContractTests.Example);
        var boundary = await Boundary(f, 1);
        var messages = AddBoundary(f.Input, boundary, 1);
        var prepared = await session.PrepareAsync(messages, null, f.Token, atBoundary: true);
        var candidate = Assert.Single(prepared, m => m.OptionalSkill);
        Assert.Equal(skill.Id, candidate.Skill!.SkillId);
        Assert.Equal(boundary, candidate.Skill.BoundaryToolId);
        Assert.True(candidate.Skill.AfterAnchor);
        Assert.Equal(candidate, prepared[^1]);
        Assert.Equal(f.Input[0].SourceMessageId, candidate.Skill.AnchorMessageId); // exact durable input owner
        var dispatched = await session.SubmitAsync(prepared, f.Token);
        Assert.False(Assert.Single(dispatched, m => m.Skill is not null).OptionalSkill);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        await session.AcceptAsync(f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        var later = await session.PrepareAsync(dispatched, null, f.Token, atBoundary: true);
        Assert.Single(later, m => m.Skill is not null);
        Assert.DoesNotContain(later, m => m.OptionalSkill);
    }

    [PostgreSqlFact]
    public async Task BoundaryProjectionSurvivesReloadWithTheSameBodyTimestampAndRole()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var tool = await Boundary(f, 1);
        var input = AddBoundary(f.Input, tool, 1);
        var session = f.Session("stable-boundary");
        var prepared = await session.PrepareAsync(input, null, f.Token, atBoundary: true, systemRole: true);
        var before = Assert.Single(prepared, m => m.Skill is not null);
        await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        var rebuilt = await f.Session("stable-boundary").PrepareAsync(input, null, f.Token, atBoundary: true, systemRole: true);
        var after = Assert.Single(rebuilt, m => m.Skill is not null);
        Assert.Equal(before.Content, after.Content);
        Assert.Equal(before.GuidanceCreatedAt, after.GuidanceCreatedAt);
        Assert.Equal(before.Skill!.BoundaryId, after.Skill!.BoundaryId);
        Assert.True(after.Skill.SystemRole);
        Assert.False(after.OptionalSkill);
    }

    [PostgreSqlFact]
    public async Task RealLookupBodiesSuppressAutomaticDeliveryButSummaryReceiptsDoNot()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var full = SkillLookupTool.Result("matched", [skill]);
        var tool = await Boundary(f, 1, SkillLookupTool.Name, full);
        var input = AddBoundary(f.Input, tool, 1, SkillLookupTool.Name, full);
        var session = f.Session("known-full");
        Assert.DoesNotContain(await session.PrepareAsync(input, null, f.Token, atBoundary: true), m => m.Skill is not null);
        var receipts = input.Select(m => m.Kind == HarnessMessageKind.ToolResult
            ? m.WithContent(SkillLookupTool.SummaryReceipt(full)) : m).ToList();
        Assert.Single(await f.Session("new-window").PrepareAsync(receipts, null, f.Token, atBoundary: true), m => m.OptionalSkill);
    }

    [PostgreSqlFact]
    public async Task ExplicitLookupCanReplaceAnUnsentAutomaticProposalWithoutLeavingADuplicate()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var session = f.Session("deferred-then-lookup");
        var proposed = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.Single(proposed, m => m.OptionalSkill);
        var full = SkillLookupTool.Result("matched", [skill]);
        var boundary = await Boundary(f, 1, SkillLookupTool.Name, full);
        var after = await session.PrepareAsync(AddBoundary(proposed, boundary, 1, SkillLookupTool.Name, full), null,
            f.Token, atBoundary: true);
        Assert.DoesNotContain(after, m => m.Skill is not null);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
    }

    [PostgreSqlFact]
    public async Task ShadowToActiveEnablesBoundarySelectionWithoutRecreatingTheSession()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Shadow, f.Token);
        var tool = await Boundary(f, 1); var input = AddBoundary(f.Input, tool, 1);
        var session = f.Session("mode-change");
        Assert.DoesNotContain(await session.PrepareAsync(input, null, f.Token, atBoundary: true), m => m.Skill is not null);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Active, f.Token);
        var output = await session.PrepareAsync(input, null, f.Token, atBoundary: true);
        Assert.Single(output, m => m.OptionalSkill);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Disabled, f.Token);
        Assert.DoesNotContain(await session.SubmitAsync(output, f.Token), m => m.Skill is not null);
        await session.AcceptAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE run_id=@run"));
    }

    [PostgreSqlFact]
    public async Task CatalogVersionDoesNotChangeWhenOnlyUsageIsRenewed()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var before = await f.Scalar("SELECT catalog_revision FROM skills WHERE id=@skill", ("skill", skill.Id));
        await f.Execute("UPDATE skills SET last_used_at=clock_timestamp() WHERE id=@skill", ("skill", skill.Id));
        Assert.Equal(before, await f.Scalar("SELECT catalog_revision FROM skills WHERE id=@skill", ("skill", skill.Id)));
        await f.Execute("UPDATE skills SET active_revision=NULL,status='retired',retirement_reason='operator' WHERE id=@skill", ("skill", skill.Id));
        Assert.NotEqual(before, await f.Scalar("SELECT catalog_revision FROM skills WHERE id=@skill", ("skill", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task ChangedTaskOrBoundaryRejectsAnOldAutomaticProposalBeforeTransport()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var first = await Boundary(f, 1);
        var session = f.Session("stale-boundary");
        var prepared = await session.PrepareAsync(AddBoundary(f.Input, first, 1), null, f.Token, atBoundary: true);
        await Boundary(f, 2);
        Assert.False(await session.IsCurrentAsync(f.Token));
        Assert.DoesNotContain(await session.SubmitAsync(prepared, f.Token), m => m.Skill is not null);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
    }

    [PostgreSqlFact]
    public async Task WithdrawalAfterPreparationCannotPublishOrRenewTheProcedure()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var session = f.Session("withdrawal");
        var prepared = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        await f.Execute("UPDATE skills SET active_revision=NULL,status='retired',retirement_reason='operator' WHERE id=@skill", ("skill", skill.Id));
        Assert.DoesNotContain(await session.SubmitAsync(prepared, f.Token), m => m.Skill is not null);
        await session.AcceptAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task CombinedOfferRejectionAbandonsOnlyDefinitelyUnsentRows()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var native = NativeSession(f, "unsent");
        var prepared = await native.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true);
        await native.SubmitAsync(prepared, f.Token);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
        await native.AbandonPreparedAsync(f.Token);
        await native.AcceptAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        Assert.Single(await native.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true), m => m.OptionalSkill);
    }

    [PostgreSqlFact]
    public async Task UncertainNativeDeliveryIsSuppressedWithoutBecomingAnAvailableProcedure()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var native = NativeSession(f, "unknown");
        var input = await native.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true);
        await native.SubmitAsync(input, f.Token);
        await native.UnknownAsync(f.Token);
        Assert.True(native.DeliveryUnknown);
        Assert.Empty(native.KnownRevisions);
        Assert.True(native.RetainedBytes > 0);
        Assert.DoesNotContain(await native.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true), m => m.Skill is not null);
        await native.AcceptAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task OpaqueCompactionDoesNotConfirmOldAutomaticOrLookupBodiesAgain()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var native = NativeSession(f, "opaque");
        var request = await native.PrepareAsync(f.Input, "zebra archive", f.Token);
        await native.SubmitAsync(request, f.Token);
        await native.StartedAsync("opaque-thread", f.Token);
        Assert.Contains(new SkillRevisionIdentity(skill.Id, skill.Revision, skill.ContentHash), native.KnownRevisions);
        var full = SkillLookupTool.Result("matched", [skill]);
        var lookupSource = Guid.NewGuid();
        var withLookup = AddBoundary(request, lookupSource, 1, SkillLookupTool.Name, full);
        native.ObserveKnownContext(withLookup);
        await native.NativeCompactedAsync(f.Token);
        native.ObserveKnownContext(withLookup);
        Assert.Empty(native.KnownRevisions);
        Assert.Empty(SkillLookupTool.KnownPresent([skill], native.KnownInput(withLookup)));
        Assert.DoesNotContain(await native.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true), m => m.Skill is not null);
        native.ObserveLookup(full, Guid.NewGuid()); // actually completed new tool response, not old history
        Assert.Contains(new SkillRevisionIdentity(skill.Id, skill.Revision, skill.ContentHash), native.KnownRevisions);
    }

    [PostgreSqlFact]
    public async Task NativeResumeReusesTheAcknowledgedThreadWindowAndFreshThreadReselects()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var provider = ProviderFor(f);
        var first = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, provider,
            f.Claim.AgentId, null, "zebra archive", f.Token, native: true, continuationScope: "account-a");
        await first.SubmitAsync(await first.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await first.StartedAsync("thread-a", f.Token);
        var resumed = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, provider,
            f.Claim.AgentId, null, "zebra archive", f.Token, native: true, continuationId: "thread-a", continuationScope: "account-a");
        Assert.DoesNotContain(await resumed.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true), m => m.Skill is not null);
        Assert.Contains(new SkillRevisionIdentity(skill.Id, skill.Revision, skill.ContentHash), resumed.KnownRevisions);
        var rebuilt = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, provider,
            f.Claim.AgentId, Guid.NewGuid(), "zebra archive", f.Token, native: true, continuationScope: "account-a");
        var request = await rebuilt.PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.Single(request, m => m.OptionalSkill);
        await rebuilt.SubmitAsync(request, f.Token);
        await rebuilt.StartedAsync("thread-b", f.Token);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
        Assert.Equal("thread-b", await f.Scalar("SELECT native_thread_id FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
    }

    [PostgreSqlFact]
    public async Task NativeBoundaryAnchorCanExpireWithoutLyingAboutProviderRetention()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var native = NativeSession(f, "anchor-retention");
        var tool = await Boundary(f, 1); var input = AddBoundary(f.Input, tool, 1);
        var request = await native.PrepareAsync(input, null, f.Token, atBoundary: true, nativeInputOnly: true);
        await native.SubmitAsync(request, f.Token);
        await native.StartedAsync("retained-thread", f.Token);
        // Normal retention is not source correction. The skill was established by
        // the unchanged user evidence, not this delivery-position tool row.
        await f.Execute("DELETE FROM tool_executions WHERE id=@tool", ("tool", tool));
        var loaded = await SkillContextSession.LoadRetainedAsync(f.ConnectionString, f.Owner, f.Claim.AgentId,
            f.Scope, "anchor-retention", f.Token);
        Assert.Equal(skill.Id, Assert.Single(loaded).Skill.Id);
        Assert.DoesNotContain(SkillContextSession.Project(f.Input, loaded), m => m.Skill is not null);
    }

    [PostgreSqlFact]
    public async Task LegacyNativeReferencesSuppressDuplicatesWithoutInventingCurrentPresence()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        await f.Execute("""
            INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status)
            VALUES(@scope,'legacy-window',@skill,1,@message,@run,'accepted');
            UPDATE execution_scopes SET provider_continuation_id='old-thread',provider_continuation_fingerprint=repeat('a',64)
            WHERE id=@scope;
            """, ("scope", f.Scope), ("skill", skill.Id));
        var session = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, ProviderFor(f),
            f.Claim.AgentId, null, "zebra archive", f.Token, native: true, continuationId: "old-thread", continuationScope: "account");
        Assert.DoesNotContain(await session.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true), m => m.Skill is not null);
        Assert.Empty(session.KnownRevisions);
        Assert.True(session.RetainedBytes > 0);
        Assert.Equal(true, await f.Scalar("SELECT native_uncertain FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
    }

    [PostgreSqlFact]
    public async Task LostNativeStartedReceiptUsesTheAcceptedRunIdentityOnResume()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var provider = ProviderFor(f);
        var first = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, provider,
            f.Claim.AgentId, null, "zebra archive", f.Token, native: true, continuationScope: "account");
        await first.SubmitAsync(await first.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        // Provider accepted the thread; its first auxiliary receipt was lost.
        // Ordinary successful run persistence later recorded the actual thread.
        await f.Execute("""
            UPDATE runs SET provider_continuation_id='accepted-thread' WHERE id=@run;
            UPDATE execution_scopes SET provider_continuation_id='accepted-thread',provider_continuation_fingerprint=repeat('b',64)
            WHERE id=@scope;
            """, ("scope", f.Scope));
        var resumed = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, provider,
            f.Claim.AgentId, null, "zebra archive", f.Token, native: true, continuationId: "accepted-thread", continuationScope: "account");
        Assert.DoesNotContain(await resumed.PrepareAsync(f.Input, "zebra archive", f.Token, nativeInputOnly: true), m => m.Skill is not null);
        Assert.Empty(resumed.KnownRevisions);
        Assert.True(resumed.RetainedBytes > 0);
    }

    [PostgreSqlFact]
    public async Task UnsentProcedureMovesToTheCurrentBoundaryRatherThanRewritingEarlierHistory()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var session = f.Session("reanchor-unsent");
        var initial = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.False(Assert.Single(initial, m => m.Skill is not null).Skill!.AfterAnchor);
        var firstTool = await Boundary(f, 1);
        var firstInput = AddBoundary(f.Input, firstTool, 1);
        var firstProposal = await session.PrepareAsync(firstInput, null, f.Token, atBoundary: true);
        Assert.Equal(firstTool, Assert.Single(firstProposal, m => m.Skill is not null).Skill!.BoundaryToolId);
        await session.SubmitAsync(firstInput, f.Token); // actual admission omitted the optional procedure
        await session.AcceptAsync(f.Token);
        // A different operation makes this a new need rather than retrying an
        // unchanged procedure that final admission already rejected.
        var secondTool = await Boundary(f, 2, "file_search");
        var nextInput = AddBoundary(firstInput, secondTool, 2, "file_search");
        var next = await session.PrepareAsync(nextInput, null, f.Token, atBoundary: true);
        var body = Assert.Single(next, m => m.Skill is not null);
        Assert.Equal(secondTool, body.Skill!.BoundaryToolId);
        Assert.Equal(body, next[^1]);
        Assert.Equal(nextInput, next.Take(nextInput.Count));
    }

    [PostgreSqlFact]
    public async Task FailedReselectionPreservesDeliveredStateButDropsAnObsoleteUnsentCandidate()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var limited = new NpgsqlConnectionStringBuilder(f.ConnectionString)
        { MaxPoolSize = 1, Timeout = 30, ApplicationName = "skill-reselection-" + Guid.NewGuid().ToString("N") }.ConnectionString;
        var session = f.Session("failed-reselection", new SkillStore(limited));
        var prepared = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.Single(prepared, message => message.OptionalSkill);
        await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(limited));
        await occupied.OpenAsync(f.Token);
        try
        {
            var failure = await Assert.ThrowsAsync<SkillSelectionUnavailableException>(() =>
                session.PrepareAsync(prepared, "unrelated astronomy", f.Token));
            Assert.DoesNotContain(failure.Messages, message => message.Skill is not null);
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
        }
        finally { await occupied.CloseAsync(); NpgsqlConnection.ClearPool(occupied); }
    }

    [PostgreSqlFact]
    public async Task AdmissionRejectedSkillWaitsForChangedNeedOrSmallerInputInsteadOfRepeatedCounting()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var session = f.Session("admission-recheck");
        var large = f.Input.Concat(new[] { HarnessMessage.Assistant(new string('x', 4096)) }).ToList();
        Assert.Single(await session.PrepareAsync(large, "zebra archive", f.Token), message => message.OptionalSkill);
        await session.SubmitAsync(large, f.Token); // real final admission omitted the procedure
        await session.AcceptAsync(f.Token);
        Assert.DoesNotContain(await session.PrepareAsync(large, "zebra archive", f.Token), message => message.OptionalSkill);
        var growing = large.Append(HarnessMessage.Assistant("More observed work, not new capacity.")).ToList();
        Assert.DoesNotContain(await session.PrepareAsync(growing, "zebra archive", f.Token), message => message.OptionalSkill);
        // A released suffix is only permission to reconsider. Normal exact
        // admission still decides whether the proposed complete body fits.
        var smaller = f.Input.Concat(new[] { HarnessMessage.Assistant("A bounded result.") }).ToList();
        Assert.Single(await session.PrepareAsync(smaller, "zebra archive", f.Token), message => message.OptionalSkill);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
    }

    private static SkillContextSession NativeSession(Fixture f, string window) =>
        new(f.ConnectionString, f.Store, f.Claim, f.Claim.AgentId, f.Scope, window, "zebra archive", native: true);
    private static ProviderConfig ProviderFor(Fixture f) => new(f.Claim.ProviderId, f.Owner, "test", f.Claim.ProviderType,
        f.Claim.ProviderBaseUrl, f.Claim.ProviderModel, f.Claim.ProviderRequestTimeout, true, 0);

    [PostgreSqlFact]
    public async Task ToolArgumentCompactionReconsidersAdmissionRejectedSkillEvenWhenResultTextGrows()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var session = f.Session("argument-admission-recheck");
        var large = f.Input.Concat(new[]
        {
            HarnessMessage.Assistant(null, [new HarnessToolCall("historical", "file_write",
                JsonSerializer.Serialize(new { path = "archive.txt", content = new string('x', 4096) }))]),
            HarnessMessage.ToolResult("historical", "")
        }).ToList();
        Assert.Single(await session.PrepareAsync(large, "zebra archive", f.Token), message => message.OptionalSkill);
        await session.SubmitAsync(large, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.DoesNotContain(await session.PrepareAsync(large, "zebra archive", f.Token), message => message.OptionalSkill);
        var compacted = f.Input.Concat(new[]
        {
            HarnessMessage.Assistant(null, [new HarnessToolCall("historical", "file_write", HarnessTranscript.SummaryDerivedArguments())]),
            HarnessMessage.ToolResult("historical", HarnessTranscript.SummaryResultContent("Wrote the historical archive file."))
        }).ToList();
        Assert.True(HarnessTranscript.MeasureUtf8(compacted) < HarnessTranscript.MeasureUtf8(large));
        Assert.Single(await session.PrepareAsync(compacted, "zebra archive", f.Token), message => message.OptionalSkill);
    }

    private static async Task<Guid> Boundary(Fixture f, int sequence, string tool = "file_read", string content = "Observed result")
    {
        var id = Guid.NewGuid();
        await f.Execute("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,provider_result_content,
                command,status,exit_code,started_at,completed_at)
            VALUES(@tool,@owner,@agent,@conversation,@run,@sequence,@sequence,@call,gen_random_uuid(),@name,'{}',@result,
                'inspect zebra archive','succeeded',0,clock_timestamp(),clock_timestamp());
            """, ("tool", id), ("sequence", sequence), ("call", "call" + sequence), ("name", tool), ("result", content));
        return id;
    }
    private static List<HarnessMessage> AddBoundary(IReadOnlyList<HarnessMessage> input, Guid source, int sequence,
        string tool = "file_read", string result = "Observed result") =>
        [.. input, HarnessMessage.Assistant(null, [new("call" + sequence, tool, "{}")]),
            HarnessMessage.ToolResult("call" + sequence, result).WithSource(source)];
}
