using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SkillEvidenceRegressionTests
{
    [PostgreSqlFact]
    public async Task DeletingOwnerWithRetainedSharedGuidanceDoesNotNotifyTheDeletedIdentity()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        Assert.NotNull(await PublishOrigin(f, origin));
        var session = f.Session("delete-owner-with-shared-guidance");
        var prepared = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.Single(prepared, message => message.OptionalSkill);
        await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE scope_id=@scope", ("scope", f.Scope)));
        await f.Execute("DELETE FROM users WHERE id=@owner");
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skills WHERE owner_user_id=@owner"));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM user_notification_events WHERE owner_user_id=@owner"));
    }

    [PostgreSqlFact]
    public async Task SharedRefinementCommittedOutOfSequenceInvalidatesPreparedSelection()
    {
        await using var f = await Fixture.Create();
        var firstOrigin = await LibraryOrigin(f);
        var secondOrigin = await LibraryOrigin(f);
        var first = Assert.IsType<StoredSkill>(await PublishOrigin(f, firstOrigin));
        StoredSkill second;
        await using (var tx = await f.Connection.BeginTransactionAsync(f.Token))
        {
            second = Assert.IsType<StoredSkill>(await f.Store.PublishAsync(f.Connection, tx, f.Owner, secondOrigin.Agent,
                SkillContractTests.Example with { Title = "Zebra archive secondary procedure" }, [secondOrigin.Proof], false, f.Token));
            await tx.CommitAsync(f.Token);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await using var earlyConnection = new NpgsqlConnection(f.ConnectionString);
        await earlyConnection.OpenAsync(deadline.Token);
        await using var early = await earlyConnection.BeginTransactionAsync(deadline.Token);
        var revisedFirst = Assert.IsType<StoredSkill>(await f.Store.PublishAsync(earlyConnection, early, f.Owner,
            firstOrigin.Agent, first.Document with { Summary = "Inspect zebra archive membership before bounded extraction." },
            [firstOrigin.Proof], false, deadline.Token, first.Id, 1));
        // The second transaction allocates a later catalog sequence value but
        // commits first. Both statements use the actual publication path.
        await using (var later = await f.Connection.BeginTransactionAsync(deadline.Token))
        {
            Assert.NotNull(await f.Store.PublishAsync(f.Connection, later, f.Owner, secondOrigin.Agent,
                second.Document with { Summary = "Verify zebra archive members against the intended destination." },
                [secondOrigin.Proof], false, deadline.Token, second.Id, 1));
            await later.CommitAsync(deadline.Token);
        }
        var session = f.Session("out-of-order-library-commits");
        var before = await session.PrepareAsync(f.Input, "zebra archive", deadline.Token);
        Assert.Contains(before, message => message.Skill is { } reference && reference.SkillId == first.Id && reference.Revision == 1);
        Assert.True(await session.IsCurrentAsync(deadline.Token));
        var originalFingerprintBefore = await f.Scalar("SELECT count(*)::text || ':' || max(catalog_revision)::text FROM skills WHERE owner_user_id=@owner AND status='active'");
        await early.CommitAsync(deadline.Token);
        var originalFingerprintAfter = await f.Scalar("SELECT count(*)::text || ':' || max(catalog_revision)::text FROM skills WHERE owner_user_id=@owner AND status='active'");
        Assert.Equal(originalFingerprintBefore, originalFingerprintAfter); // demonstrates the old collision
        Assert.False(await session.IsCurrentAsync(deadline.Token));
        var after = await session.PrepareAsync(f.Input, "zebra archive", deadline.Token);
        Assert.Contains(after, message => message.Skill is { } reference && reference.SkillId == revisedFirst.Id && reference.Revision == 2);
        Assert.DoesNotContain(after, message => message.Skill is { } reference && reference.SkillId == first.Id && reference.Revision == 1);
        Assert.True(await session.IsCurrentAsync(deadline.Token));
    }

    [PostgreSqlFact]
    public async Task UncommittedOrRolledBackSharedRefinementDoesNotInvalidateSelection()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var session = f.Session("uncommitted-library-change");
        await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var writer = new NpgsqlConnection(f.ConnectionString);
        await writer.OpenAsync(deadline.Token);
        await using var tx = await writer.BeginTransactionAsync(deadline.Token);
        Assert.NotNull(await f.Store.PublishAsync(writer, tx, f.Owner, origin.Agent,
            skill.Document with { Summary = "A proposed zebra archive refinement that is not committed." },
            [origin.Proof], false, deadline.Token, skill.Id, 1));
        Assert.True(await session.IsCurrentAsync(deadline.Token));
        await tx.RollbackAsync(deadline.Token);
        Assert.True(await session.IsCurrentAsync(deadline.Token));
        Assert.Equal(1, Assert.Single(await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra archive", f.Token)).Revision);
    }

    [PostgreSqlFact]
    public async Task LegacyIdenticalProceduresUseOneLookupSlotWithoutMergingSourceIdentities()
    {
        await using var f = await Fixture.Create();
        var firstOrigin = await LibraryOrigin(f);
        var first = Assert.IsType<StoredSkill>(await PublishOrigin(f, firstOrigin));
        var legacyCopies = new List<Guid> { first.Id };
        for (var index = 0; index < 2; index++)
        {
            var origin = await LibraryOrigin(f);
            var copy = Guid.NewGuid();
            var evidenceKey = SkillContract.HashContent($"{origin.Proof.Kind}:{origin.Proof.Id:D}:{origin.Proof.ContentHash}");
            var sourceKey = SkillContract.HashContent(evidenceKey + "\n" + first.ContentHash);
            // Recreate a valid pre-global publication with its own original
            // evidence. New publication correctly refuses this exact-body copy.
            await using var tx = await f.Connection.BeginTransactionAsync(f.Token);
            await using var insert = f.Command("""
                INSERT INTO skills(id,owner_user_id,agent_id,active_revision,status,source_key,evidence_key)
                VALUES(@copy,@owner,@origin,1,'active',@source_key,@evidence_key);
                INSERT INTO skill_revisions(skill_id,revision,evidence_key,document,body,content_hash,validation,search_vector)
                SELECT @copy,1,@evidence_key,document,body,content_hash,validation,search_vector
                FROM skill_revisions WHERE skill_id=@first AND revision=1;
                INSERT INTO skill_revision_sources(skill_id,revision,kind,source_id,content_hash)
                VALUES(@copy,1,'message',@evidence,@evidence_hash);
                """, tx, ("copy", copy), ("origin", origin.Agent), ("source_key", sourceKey),
                ("evidence_key", evidenceKey), ("first", first.Id), ("evidence", origin.Evidence),
                ("evidence_hash", origin.Proof.ContentHash));
            await insert.ExecuteNonQueryAsync(f.Token);
            await tx.CommitAsync(f.Token);
            legacyCopies.Add(copy);
        }
        var alternativeOrigin = await LibraryOrigin(f);
        StoredSkill alternative;
        await using (var tx = await f.Connection.BeginTransactionAsync(f.Token))
        {
            alternative = Assert.IsType<StoredSkill>(await f.Store.PublishAsync(f.Connection, tx, f.Owner, alternativeOrigin.Agent,
                first.Document with { Title = "Zebra archive separate verification" }, [alternativeOrigin.Proof], false, f.Token));
            await tx.CommitAsync(f.Token);
        }
        var matches = await f.Store.LookupAsync(f.Owner, f.Claim.AgentId, "zebra archive", f.Token);
        Assert.Equal(2, matches.Count);
        Assert.Single(matches, skill => skill.Body == first.Body);
        Assert.Contains(matches, skill => skill.Id == alternative.Id);
        Assert.Equal(4L, await f.Scalar("SELECT count(*) FROM skills WHERE owner_user_id=@owner"));
        foreach (var id in legacyCopies)
            Assert.Equal(first.Body, (await f.Store.GetRevisionAsync(f.Owner, f.Claim.AgentId, id, 1, f.Token))!.Body);
        // Learning receives separate comparison statuses/provenance, as before.
        Assert.Equal(3, (await f.Store.SearchForLearningAsync(f.Owner, f.Claim.AgentId, "zebra archive", f.Token)).Count);
        var prepared = await f.Session("legacy-body-reuse").PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.Equal(2, prepared.Count(message => message.OptionalSkill));
    }

    [PostgreSqlFact]
    public async Task RefinementAfterOriginRemovalKeepsNewEvidenceAndCrossAgentWithdrawal()
    {
        await using var f = await Fixture.Create();
        var origin = await LibraryOrigin(f);
        var refiner = await LibraryOrigin(f);
        var unrelated = await LibraryOrigin(f);
        var original = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        await f.Execute("DELETE FROM agents WHERE id=@origin AND owner_user_id=@owner", ("origin", origin.Agent));
        StoredSkill refined;
        await using (var tx = await f.Connection.BeginTransactionAsync(f.Token))
        {
            refined = Assert.IsType<StoredSkill>(await f.Store.PublishAsync(f.Connection, tx, f.Owner, refiner.Agent,
                original.Document with { Summary = "Validate zebra archive extraction against the separately checked destination." },
                [refiner.Proof], false, f.Token, original.Id, 1));
            await tx.CommitAsync(f.Token);
        }
        Assert.Equal(2, refined.Revision);
        Assert.IsType<DBNull>(await f.Scalar("SELECT agent_id FROM skills WHERE id=@id", ("id", original.Id)));
        Assert.Equal(false, await f.Scalar("SELECT available FROM skill_revision_sources WHERE skill_id=@id AND revision=1", ("id", original.Id)));
        Assert.Equal(true, await f.Scalar("SELECT available FROM skill_revision_sources WHERE skill_id=@id AND revision=2", ("id", original.Id)));
        var session = f.Session("refined-orphan-consumer");
        var prepared = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        Assert.Equal(2, Assert.Single(prepared, message => message.OptionalSkill).Skill!.Revision);
        await session.SubmitAsync(prepared, f.Token);
        await session.AcceptAsync(f.Token);
        await f.Execute("UPDATE messages SET content='Correction: the claimed validation was not established.' WHERE id=@evidence", ("evidence", refiner.Evidence));
        Assert.Equal("source_corrected", await f.Scalar("SELECT retirement_reason FROM skills WHERE id=@id", ("id", original.Id)));
        Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        Assert.Equal("running", await f.Scalar("SELECT status FROM runs WHERE id=@other", ("other", unrelated.Run)));
        Assert.Empty(await f.Store.LookupAsync(f.Owner, unrelated.Agent, "zebra archive", f.Token));
    }

    [PostgreSqlFact]
    public async Task OwnerDeletionCleansTheSharedLibraryWithRealWithdrawalTriggersEnabled()
    {
        await using var f = await Fixture.Create();
        await using var other = await Fixture.Create();
        var unrelatedSkill = await other.Publish(SkillContractTests.Example);
        var origin = await LibraryOrigin(f);
        var skill = Assert.IsType<StoredSkill>(await PublishOrigin(f, origin));
        var retired = await f.Publish(SkillContractTests.Example with { Title = "Zebra archive historical variant" });
        await f.Execute("DELETE FROM skills WHERE id=@id", ("id", retired.Id));
        Assert.Equal(1L, await f.Scalar("SELECT count(*) FROM skill_revision_tombstones WHERE owner_user_id=@owner"));
        await f.Execute("DELETE FROM agents WHERE id=@origin", ("origin", origin.Agent));
        var session = f.Session("owner-delete-real-triggers");
        await session.SubmitAsync(await session.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await session.AcceptAsync(f.Token);
        await f.Execute("DELETE FROM users WHERE id=@owner");
        foreach (var table in new[] { "skills", "skill_source_tombstones", "skill_revision_tombstones" })
            Assert.Equal(0L, await f.Scalar($"SELECT count(*) FROM {table} WHERE owner_user_id=@owner"));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_context_deliveries WHERE skill_id=@id", ("id", skill.Id)));
        Assert.Equal(unrelatedSkill.Id, Assert.Single(await other.Store.LookupAsync(other.Owner, other.Claim.AgentId, "zebra archive", other.Token)).Id);
        Assert.Equal("running", await other.Scalar("SELECT status FROM runs WHERE id=@run"));
    }
}
