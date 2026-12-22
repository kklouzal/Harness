using Npgsql;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SkillEvidenceRegressionTests
{
    [PostgreSqlFact]
    public async Task RetainedSkillLoadFailureCannotBecomeAnOptionalEmptyPrompt()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var original = f.Session("required-load");
        var input = await original.SubmitAsync(await original.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await original.AcceptAsync(f.Token);
        var expected = Assert.Single(input, message => message.Skill is not null).Content;
        var limited = new NpgsqlConnectionStringBuilder(f.ConnectionString)
        { MaxPoolSize = 1, Timeout = 30, ApplicationName = $"required-skill-load-{Guid.NewGuid():N}" }.ConnectionString;
        await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(limited));
        await occupied.OpenAsync(f.Token);
        var session = new SkillContextSession(limited, f.Store, f.Claim, f.Claim.AgentId, f.Scope,
            "required-load", "zebra archive");
        try
        {
            var failure = await Assert.ThrowsAsync<ProviderContextUnavailableException>(() =>
                session.PrepareAsync(f.Input, null, f.Token));
            Assert.Contains("could not be loaded", failure.Message);
            Assert.NotNull(failure.InnerException);
            Assert.False(f.Token.IsCancellationRequested);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
            await occupied.CloseAsync();
            var recovered = await session.PrepareAsync(f.Input, null, f.Token);
            var retained = Assert.Single(recovered, message => message.Skill is not null);
            Assert.Equal(expected, retained.Content);
            Assert.Equal(skill.Id, retained.Skill!.SkillId);
            Assert.False(retained.OptionalSkill);
        }
        finally
        {
            await occupied.CloseAsync();
            NpgsqlConnection.ClearPool(occupied);
        }
    }

    [PostgreSqlFact]
    public async Task CallerCancellationDuringRequiredSkillLoadingRemainsCancellation()
    {
        await using var f = await Fixture.Create();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Session("cancel-required-load").PrepareAsync(f.Input, "zebra archive", cancelled.Token));
    }

    [PostgreSqlFact]
    public async Task OptionalSearchFailurePreservesAnAlreadyLoadedAcceptedProcedure()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var limited = new NpgsqlConnectionStringBuilder(f.ConnectionString)
        { MaxPoolSize = 1, Timeout = 30, ApplicationName = $"optional-skill-search-{Guid.NewGuid():N}" }.ConnectionString;
        var session = f.Session("loaded-search-failure", new SkillStore(limited));
        var input = await session.SubmitAsync(await session.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await session.AcceptAsync(f.Token);
        await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(limited));
        await occupied.OpenAsync(f.Token);
        try
        {
            var failure = await Assert.ThrowsAsync<SkillSelectionUnavailableException>(() =>
                session.PrepareAsync(input, "different telescope operation", f.Token));
            var retained = Assert.Single(failure.Messages, message => message.Skill is not null);
            Assert.Equal(skill.Id, retained.Skill!.SkillId);
            Assert.Equal(SkillContextSession.Render(skill), retained.Content);
            Assert.False(retained.OptionalSkill);
            Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        }
        finally
        {
            await occupied.CloseAsync();
            NpgsqlConnection.ClearPool(occupied);
        }
    }

    [PostgreSqlFact]
    public async Task NewAcceptedProcedureAfterOpaqueCompactionDoesNotReconfirmOldProcedures()
    {
        await using var f = await Fixture.Create();
        var old = await f.Publish(SkillContractTests.Example);
        var session = NativeSession(f, "post-compaction-presence");
        await session.SubmitAsync(await session.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await session.StartedAsync("post-compaction-thread", f.Token);
        Assert.Contains(new SkillRevisionIdentity(old.Id, old.Revision, old.ContentHash), session.KnownRevisions);
        await session.NativeCompactedAsync(f.Token);
        Assert.Empty(session.KnownRevisions);
        var fresh = await f.Publish(AlternateArchiveProcedure());
        var tool = await Boundary(f, 1);
        var input = AddBoundary(f.Input, tool, 1);
        var prepared = await session.PrepareAsync(input, null, f.Token, atBoundary: true, nativeInputOnly: true);
        Assert.Equal(fresh.Id, Assert.Single(prepared, message => message.OptionalSkill).Skill!.SkillId);
        await session.SubmitAsync(prepared, f.Token);
        Assert.DoesNotContain(new SkillRevisionIdentity(fresh.Id, fresh.Revision, fresh.ContentHash), session.KnownRevisions);
        await session.AcceptAsync(f.Token);
        var known = Assert.Single(session.KnownRevisions);
        Assert.Equal(new SkillRevisionIdentity(fresh.Id, fresh.Revision, fresh.ContentHash), known);
        Assert.Contains(fresh.Id, SkillLookupTool.KnownPresent([fresh], session.KnownInput(input)));
        Assert.DoesNotContain(old.Id, SkillLookupTool.KnownPresent([old], session.KnownInput(input)));
        Assert.Equal(true, await f.Scalar("SELECT native_uncertain FROM skill_context_deliveries WHERE skill_id=@skill", ("skill", old.Id)));
        Assert.Equal(false, await f.Scalar("SELECT native_uncertain FROM skill_context_deliveries WHERE skill_id=@skill", ("skill", fresh.Id)));

        var resumed = await SkillContextSession.CreateAsync(f.ConnectionString, f.Store, f.Claim, ProviderFor(f),
            f.Claim.AgentId, null, "zebra archive", f.Token, native: true,
            continuationId: "post-compaction-thread", continuationScope: "test-account");
        Assert.DoesNotContain(await resumed.PrepareAsync(f.Input, null, f.Token, nativeInputOnly: true), message => message.Skill is not null);
        Assert.Equal(known, Assert.Single(resumed.KnownRevisions));
        await resumed.NativeCompactedAsync(f.Token);
        await resumed.AcceptAsync(f.Token); // no new transmitted body after this compaction
        Assert.Empty(resumed.KnownRevisions);
        Assert.Equal(true, await f.Scalar("SELECT native_uncertain FROM skill_context_deliveries WHERE skill_id=@skill", ("skill", fresh.Id)));
    }

    [PostgreSqlFact]
    public async Task LateAcceptanceAfterCompactionDoesNotInventCurrentProcedurePresence()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var session = NativeSession(f, "late-post-compaction-receipt");
        var proposed = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        await session.SubmitAsync(proposed, f.Token);
        // Compaction is observed after input submission but before local receipt
        // persistence. Event order must not resurrect proof of the old body.
        await session.NativeCompactedAsync(f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Empty(session.KnownRevisions);
        Assert.Empty(SkillLookupTool.KnownPresent([skill], session.KnownInput(proposed)));
        Assert.Equal(true, await f.Scalar("SELECT native_uncertain FROM skill_context_deliveries WHERE skill_id=@skill", ("skill", skill.Id)));
    }

    [PostgreSqlFact]
    public async Task RepeatedFreshnessReadsNeverReplaceThePreparedSelectionProof()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var first = await Boundary(f, 1);
        var session = f.Session("unchanged-freshness-proof");
        var proposal = await session.PrepareAsync(AddBoundary(f.Input, first, 1), null, f.Token, atBoundary: true);
        Assert.True(await session.IsCurrentAsync(f.Token));
        await Boundary(f, 2);
        Assert.False(await session.IsCurrentAsync(f.Token));
        Assert.False(await session.IsCurrentAsync(f.Token));
        Assert.DoesNotContain(await session.SubmitAsync(proposal, f.Token), message => message.Skill is not null);
        await session.AcceptAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE run_id=@run"));
    }

    [PostgreSqlFact]
    public async Task NativeRunLookupRecognizesOnlyTheNewBodyAcknowledgedAfterCompaction()
    {
        await using var f = await Fixture.Create();
        var old = await f.Publish(SkillContractTests.Example);
        var directory = Directory.CreateTempSubdirectory("harness-skill-presence-");
        try
        {
            var settings = TestWorkspaces.Create(directory.FullName);
            var workspace = settings.EnsureAgentWorkspace(f.Claim.OwnerUserId, f.Claim.AgentId);
            await File.WriteAllTextAsync(Path.Combine(workspace, "archive-note.txt"), "Check archive contents.", f.Token);
            StoredSkill? fresh = null;
            var invocations = 0;
            var executor = new BoundaryExecutor(async (_, request, token) =>
            {
                invocations++;
                Assert.NotNull(request.GoalGuidance);
                Assert.NotNull(request.OrderedToolCallback);
                Assert.Contains(request.Messages, message => message.Skill?.SkillId == old.Id);
                await request.GoalGuidance.Started("thread-skills", token);
                await request.GoalGuidance.Compacted(token);
                fresh = await f.Publish(AlternateArchiveProcedure());
                var result = await request.OrderedToolCallback(new(new("inspect-new", FileTools.ReadName, "{\"path\":\"archive-note.txt\"}"), []), token);
                Assert.True(result.Success);
                request.UsageUpdatedCallback?.Invoke(new(1000, 10, 0, ContextTokens: 1000, ContextMaximumTokens: 65536));
                var offer = await request.GoalGuidance.Prepare(token);
                Assert.NotNull(offer);
                Assert.Contains(fresh.Body, offer.Content);
                Assert.DoesNotContain(old.Body, offer.Content);
                Assert.True(await offer.BeforeSend(token));
                await offer.Settled(true, token);
                result = await request.OrderedToolCallback(new(new("lookup-new", SkillLookupTool.Name, "{\"query\":\"checksumzebra\"}"), []), token);
                Assert.True(result.Success);
                using (var lookup = JsonDocument.Parse(result.Content))
                {
                    var item = Assert.Single(lookup.RootElement.GetProperty("skills").EnumerateArray());
                    Assert.Equal(fresh.Id, item.GetProperty("id").GetGuid());
                    Assert.Equal("already_available", item.GetProperty("delivery").GetString());
                    Assert.False(item.TryGetProperty("body", out var unusedBody));
                }
                Assert.Null(await request.GoalGuidance.Prepare(token));
                return Final(true);
            }, systemRole: false);
            await RunWorker.ExecuteClaimedRunAsync(f.ConnectionString, settings, f.Claim, executor, null,
                ProviderCapabilities.Chat | ProviderCapabilities.InlineToolExecution | ProviderCapabilities.NativeContinuation,
                cancellationToken: f.Token, providerNativeContinuation: executor, skillStore: f.Store);
            Assert.Equal(1, invocations);
            Assert.NotNull(fresh);
            Assert.Equal(2L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", fresh.Id)));
            Assert.Equal("succeeded", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static SkillDocument AlternateArchiveProcedure() => SkillContractTests.Example with
    {
        Title = "Validate checksumzebra archive entries",
        Summary = "Check checksumzebra archive integrity before extraction.",
        UseWhen = "Inspecting checksumzebra archive entries.",
        Procedure = ["List each archive entry and compare its stored checksum before extracting."]
    };
}
