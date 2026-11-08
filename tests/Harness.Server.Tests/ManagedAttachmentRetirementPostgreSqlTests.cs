using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ManagedAttachmentRetirementPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedChannelEventPreservesNativeProvenanceThroughManualOrAgedRetirement(bool aged)
    {
        await using var fixture = await Fixture.CreateAsync("channel");
        await fixture.ExecuteAsync("DELETE FROM channel_inbound_events WHERE account_id=@account");
        Assert.True(await fixture.ScalarAsync<bool>("SELECT source_channel_event_id IS NULL AND native_source_attachment_id='retirement-native-file' FROM message_attachments WHERE id=@id"));
        if (aged)
        {
            await fixture.ExecuteAsync("UPDATE message_attachments SET created_at=clock_timestamp()-interval '121 days' WHERE id=@id");
            Assert.Equal(1L, (await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId)).EligibleStagedFileCount);
            Assert.Equal(1, await fixture.Store.RemoveAbandonedStagedFilesAsync());
        }
        else
        {
            await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
                new(fixture.Copy.OwnerUserId, "Orphaned channel retirement"), fixture.Root.FullName);
            using var client = factory.CreateClient();
            using var response = await client.DeleteAsync(fixture.DeletePath);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT source_channel_event_id IS NULL AND native_source_attachment_id='retirement-native-file' AND completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.SourcePath)));
    }

    [PostgreSqlTheory]
    [InlineData("upload")]
    [InlineData("tool")]
    public async Task WorktreeCopiesRetireFromTheirConversationRootUnderHarness(string source)
    {
        await using var fixture = await Fixture.CreateAsync(source, project: Guid.NewGuid());
        var area = source == "tool" ? "outbox" : "inbox";
        Assert.StartsWith($".harness/{area}/", fixture.Copy.WorkspacePath, StringComparison.Ordinal);
        await fixture.RetireAsync();
        Assert.Equal(area, await fixture.ScalarAsync<string>("SELECT managed_area FROM managed_attachment_retirements WHERE attachment_id=@id"));

        // Without its coding binding the conversation resolves to the agent
        // workspace; absence there is not proof, so the copy stays retained.
        var unresolved = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
            fixture.ConnectionString, fixture.Settings.AgentRoots(), fixture.Copy, explicitReconciliation: true, CancellationToken.None));
        Assert.Equal("workspace_unavailable", unresolved.ErrorCode);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));

        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
            explicitReconciliation: true, CancellationToken.None));
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.SourcePath)));
        Assert.True(Directory.Exists(fixture.AgentWorkspace), "Retirement prunes only the copy's own directory.");
        Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    // A filesystem that refuses rename flags (a remote project's share on NFS answers RENAME_NOREPLACE with EINVAL): the
    // journal still captures, proves and removes the copy instead of recording cleanup_unavailable on every pass.
    [PostgreSqlFact]
    public async Task ACopyRetiresWhereRenameFlagsAreRefused()
    {
        await using var fixture = await Fixture.CreateAsync("upload", project: Guid.NewGuid());
        await fixture.RetireAsync();
        WorkspaceFileSystem.RenameForTesting.Value = WorkspaceFileSystem.RefuseRenameFlags;
        try
        {
            Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
                explicitReconciliation: false, CancellationToken.None));
        }
        finally { WorkspaceFileSystem.RenameForTesting.Value = null; }
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.False(File.Exists(fixture.QuarantinePath));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT captured_at IS NOT NULL AND completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    // A capture rename the kernel or the share's server refused (EIO, ESTALE), with or without rename flags (an NFS share
    // takes the plain rename after RENAME_NOREPLACE's EINVAL), leaves the original where it was. Its intent is released, so
    // the next automatic attempt captures and finishes instead of blocking the copy as capture_unconfirmed for good.
    [PostgreSqlTheory]
    [InlineData(5, false)]
    [InlineData(116, false)]
    [InlineData(5, true)]
    [InlineData(116, true)]
    public async Task ADefinitelyRefusedCaptureReleasesItsIntentSoALaterAttemptFinishes(int errno, bool withoutRenameFlags)
    {
        await using var fixture = await Fixture.CreateAsync(project: withoutRenameFlags ? Guid.NewGuid() : null);
        await fixture.RetireAsync();
        var renames = 0;
        WorkspaceFileSystem.RenameForTesting.Value = (flags, _) =>
        {
            renames++;
            return withoutRenameFlags && flags != 0 ? 22 : errno;
        };
        try
        {
            var failed = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
                fixture.ConnectionString, fixture.Roots, fixture.Copy, explicitReconciliation: false, CancellationToken.None));
            Assert.Equal("cleanup_unavailable", failed.ErrorCode);
        }
        finally { WorkspaceFileSystem.RenameForTesting.Value = null; }
        Assert.Equal(withoutRenameFlags ? 2 : 1, renames);
        Assert.True(await fixture.ScalarAsync<bool>("""
            SELECT capture_attempt_id IS NULL AND capture_started_at IS NULL AND captured_at IS NULL
                AND last_error_code='cleanup_unavailable' AND automatic_attempts=1
            FROM managed_attachment_retirements WHERE attachment_id=@id
            """));
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        Assert.False(File.Exists(fixture.QuarantinePath));

        await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET available_at=clock_timestamp()-interval '1 second' WHERE attachment_id=@id");
        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
            explicitReconciliation: false, CancellationToken.None));
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.False(File.Exists(fixture.QuarantinePath));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NOT NULL AND automatic_attempts=2 FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    // A failed capture whose move may have happened keeps its intent: a transport that gave up waiting (the server may still
    // perform it), a server that performed it and reported an error, or an original name that no longer holds the unchanged
    // entry it held just before (replaced by a file with the same bytes, or written). Only an existing private copy can then
    // prove the capture; otherwise the copy is blocked as capture_unconfirmed and whatever the name holds stays.
    [PostgreSqlTheory]
    [InlineData("timed_out")]
    [InlineData("performed")]
    [InlineData("replaced")]
    [InlineData("written")]
    public async Task ACaptureFailureThatMayHaveMovedTheOriginalKeepsItsIntent(string failure)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RetireAsync();
        var replacement = fixture.SourcePath + ".replacement";
        WorkspaceFileSystem.RenameForTesting.Value = (_, rename) =>
        {
            switch (failure)
            {
                case "timed_out": return 110;
                case "performed": Assert.Equal(0, rename()); return 5;
                case "replaced":
                    // Another inode with the same bytes, created before the original's name is reused.
                    File.WriteAllBytes(replacement, Fixture.Bytes);
                    File.Move(replacement, fixture.SourcePath, overwrite: true);
                    return 5;
                default: File.AppendAllText(fixture.SourcePath, "!"); return 5;
            }
        };
        try
        {
            var failed = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
                fixture.ConnectionString, fixture.Roots, fixture.Copy, explicitReconciliation: false, CancellationToken.None));
            Assert.Equal("cleanup_unavailable", failed.ErrorCode);
        }
        finally { WorkspaceFileSystem.RenameForTesting.Value = null; }
        var nonce = await fixture.ScalarAsync<Guid>("SELECT COALESCE(capture_attempt_id,'00000000-0000-0000-0000-000000000000') FROM managed_attachment_retirements WHERE attachment_id=@id");
        Assert.NotEqual(Guid.Empty, nonce);

        await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET available_at=clock_timestamp()-interval '1 second' WHERE attachment_id=@id");
        if (failure == "performed")
        {
            Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
                explicitReconciliation: false, CancellationToken.None));
            Assert.False(File.Exists(fixture.SourcePath));
            Assert.False(File.Exists(fixture.QuarantinePath));
        }
        else
        {
            var blocked = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
                fixture.ConnectionString, fixture.Roots, fixture.Copy, explicitReconciliation: false, CancellationToken.None));
            Assert.Equal("capture_unconfirmed", blocked.ErrorCode);
            Assert.Equal(failure == "written" ? Fixture.Bytes.Concat("!"u8.ToArray()).ToArray() : Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
            Assert.False(File.Exists(fixture.QuarantinePath));
        }
        Assert.Equal(nonce, await fixture.ScalarAsync<Guid>("SELECT capture_attempt_id FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    // The identity trigger admits the release of an uncaptured intent and nothing else: an intent never becomes another or
    // restarts, and a captured one is never released.
    [PostgreSqlFact]
    public async Task TheIdentityTriggerAdmitsOnlyTheReleaseOfAnUncapturedIntent()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RetireAsync();
        const string intent = "UPDATE managed_attachment_retirements SET capture_attempt_id=gen_random_uuid(),capture_started_at=clock_timestamp() WHERE attachment_id=@id";
        const string release = "UPDATE managed_attachment_retirements SET capture_attempt_id=NULL,capture_started_at=NULL WHERE attachment_id=@id";
        await fixture.ExecuteAsync(intent);
        foreach (var change in new[] { intent, "UPDATE managed_attachment_retirements SET capture_started_at=clock_timestamp() WHERE attachment_id=@id" })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(change));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
            Assert.Contains("immutable", refused.MessageText, StringComparison.Ordinal);
        }
        await fixture.ExecuteAsync(release);
        Assert.True(await fixture.ScalarAsync<bool>("SELECT capture_attempt_id IS NULL AND capture_started_at IS NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));

        await fixture.ExecuteAsync(intent);
        await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET captured_at=clock_timestamp() WHERE attachment_id=@id");
        var captured = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(
            "UPDATE managed_attachment_retirements SET capture_attempt_id=NULL,capture_started_at=NULL,captured_at=NULL WHERE attachment_id=@id"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, captured.SqlState);
        Assert.Contains("immutable", captured.MessageText, StringComparison.Ordinal);
        Assert.True(await fixture.ScalarAsync<bool>("SELECT capture_attempt_id IS NOT NULL AND captured_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    // An offline remote project share is an unavailable root: the failure is the typed cleanup
    // outcome (retained copy, bounded retry), never an untyped exception that aborts the sweep.
    [PostgreSqlFact]
    public async Task AnOfflineProjectShareRetainsTheWorktreeCopyAsAnUnavailableRoot()
    {
        await using var fixture = await Fixture.CreateAsync("upload", project: Guid.NewGuid());
        await fixture.RetireAsync();
        var source = new TestCodingRoots();
        source.Bindings[fixture.Copy.ConversationId] = new(Guid.NewGuid(), fixture.Copy.ConversationId, CodingMode.Plan);
        var offline = new ExecutionRootResolver(fixture.Settings, source, new OfflineProjectTrees());
        var unavailable = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
            fixture.ConnectionString, offline, fixture.Copy, explicitReconciliation: true, CancellationToken.None));
        Assert.Equal("workspace_unavailable", unavailable.ErrorCode);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        Assert.False(await fixture.ScalarAsync<bool>("SELECT completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));

        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
            explicitReconciliation: true, CancellationToken.None));
        Assert.False(File.Exists(fixture.SourcePath));
    }

    // A remote project's worktree copy is captured to the quarantine on its share, which is found only through the worktree's
    // project. With the worktree gone (its root changed after capture) or the share offline, absence from the managed root's
    // quarantine proves nothing: the receipt stays pending instead of completing over a copy left on the share.
    [PostgreSqlFact]
    public async Task ACapturedWorktreeCopyStaysPendingWhileItsShareQuarantineCannotBeSeen()
    {
        await using var fixture = await Fixture.CreateAsync("upload", project: Guid.NewGuid());
        await fixture.RetireAsync();
        // Captured elsewhere than the managed root's quarantine, which holds nothing.
        File.Delete(fixture.SourcePath);
        await fixture.ExecuteAsync("""
            UPDATE managed_attachment_retirements SET capture_attempt_id=gen_random_uuid(),capture_started_at=clock_timestamp(),
                captured_at=clock_timestamp() WHERE attachment_id=@id;
            """);
        Assert.False(File.Exists(fixture.QuarantinePath));

        var removed = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
            fixture.ConnectionString, fixture.Settings.AgentRoots(), fixture.Copy, explicitReconciliation: false, CancellationToken.None));
        Assert.Equal("workspace_unavailable", removed.ErrorCode);

        var source = new TestCodingRoots();
        source.Bindings[fixture.Copy.ConversationId] = new(Guid.NewGuid(), fixture.Copy.ConversationId, CodingMode.Plan);
        var offline = new ExecutionRootResolver(fixture.Settings, source, new OfflineProjectTrees());
        var unseen = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
            fixture.ConnectionString, offline, fixture.Copy, explicitReconciliation: true, CancellationToken.None, confirmMissingCopies: true));
        Assert.Equal("workspace_unavailable", unseen.ErrorCode);
        Assert.False(await fixture.ScalarAsync<bool>("SELECT completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));

        // Seen through the worktree's project again (here on the managed root's own mount), absence is proof.
        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
            explicitReconciliation: true, CancellationToken.None));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    private sealed class OfflineProjectTrees : IProjectTreeGate
    {
        public Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
            throw new ProjectStorageOfflineException(projectId, "The test share is unreachable.");
    }

    [PostgreSqlFact]
    public async Task ExactLegacyPathCheckUpgradesAndUnknownDefinitionsFailClosed()
    {
        await using var fixture = await Fixture.CreateAsync(ownSchema: true);
        await fixture.RetireAsync();
        var receipt = await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id");
        // Named legacy check, and the same expression under PostgreSQL's
        // generated name from tables created before the check was named.
        await fixture.ExecuteAsync("""
            ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_path_check;
            ALTER TABLE managed_attachment_retirements DROP CONSTRAINT IF EXISTS managed_attachment_retirements_check;
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_path_check
                CHECK (workspace_relative_path=managed_area||'/'||attachment_id::text||'/'||original_file_name);
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_check
                CHECK (workspace_relative_path=managed_area||'/'||attachment_id::text||'/'||original_file_name);
            """);
        await TestDatabase.InitializeAsync(fixture.Configuration);
        await TestDatabase.InitializeAsync(fixture.Configuration);
        Assert.Equal(0L, await fixture.ScalarAsync<long>(
            "SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname='managed_attachment_retirements_check'"));
        Assert.Equal(receipt, await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id"));
        Assert.Equal(0L, await fixture.PathMigrationScratchCountAsync());
        Assert.True(await fixture.ScalarAsync<bool>("""
            SELECT convalidated AND pg_get_constraintdef(oid) LIKE '%.harness/%' FROM pg_constraint
            WHERE conrelid='managed_attachment_retirements'::regclass AND conname='managed_attachment_retirements_path_check'
            """));
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync("""
            INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                workspace_relative_path,original_file_name,managed_area,byte_length,sha256,reason)
            SELECT @extra,@owner,@agent,@conversation,'.other/inbox/'||@extra::text||'/x.txt','x.txt','inbox',
                byte_length,sha256,'user_deleted' FROM managed_attachment_retirements WHERE attachment_id=@id;
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);

        await fixture.ExecuteAsync("""
            ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_path_check;
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_path_check CHECK (TRUE);
            """);
        try
        {
            var before = await fixture.SchemaAndReceiptsSnapshotAsync();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
            Assert.Contains("named retirement path constraint has an unknown definition", failure.MessageText, StringComparison.Ordinal);
            Assert.Equal(before, await fixture.SchemaAndReceiptsSnapshotAsync());
            Assert.Equal(0L, await fixture.PathMigrationScratchCountAsync());
        }
        finally
        {
            await fixture.ExecuteAsync("""
                ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_path_check;
                ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_path_check
                    CHECK (workspace_relative_path=managed_area||'/'||attachment_id::text||'/'||original_file_name);
                """);
            await TestDatabase.InitializeAsync(fixture.Configuration);
        }
    }

    [PostgreSqlFact]
    public async Task ExactLegacyProvenanceChecksUpgradeWithoutChangingImmutablePendingReceipts()
    {
        await using var fixture = await Fixture.CreateAsync("channel", ownSchema: true);
        await fixture.RetireAsync();
        var before = await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id");
        await fixture.InstallLegacyProvenanceChecksAsync();
        await TestDatabase.InitializeAsync(fixture.Configuration);
        Assert.Equal(before, await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id"));
        Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname IN ('managed_attachment_retirements_channel_source_check','managed_attachment_retirements_source_kind_check') AND convalidated"));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname IN ('managed_attachment_retirements_check1','managed_attachment_retirements_check2')"));
        await TestDatabase.InitializeAsync(fixture.Configuration);
        Assert.Equal(before, await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id"));
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
    }

    [PostgreSqlFact]
    public async Task InvalidRetainedLegacyNativeIdFailsUpgradeAtomicallyWithoutCoercionOrDeletingHistory()
    {
        await using var fixture = await Fixture.CreateAsync("channel", ownSchema: true);
        await fixture.RetireAsync();
        await fixture.InstallLegacyProvenanceChecksAsync();
        await fixture.ExecuteAsync("""
            INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                source_channel_event_id,native_source_attachment_id,reason)
            SELECT @extra,@owner,@agent,@conversation,'inbox/'||@extra::text||'/invalid.txt','invalid.txt','inbox',
                byte_length,sha256,source_channel_event_id,repeat('x',501),'channel_discarded'
            FROM managed_attachment_retirements WHERE attachment_id=@id;
            """);
        var before = await fixture.ScalarAsync<string>("SELECT json_agg(row_to_json(receipt) ORDER BY attachment_id)::text FROM managed_attachment_retirements receipt WHERE owner_user_id=@owner");
        var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(before, await fixture.ScalarAsync<string>("SELECT json_agg(row_to_json(receipt) ORDER BY attachment_id)::text FROM managed_attachment_retirements receipt WHERE owner_user_id=@owner"));
        Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname IN ('managed_attachment_retirements_check1','managed_attachment_retirements_check2')"));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass AND conname='managed_attachment_retirements_channel_source_check'"));
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
    }

    [PostgreSqlTheory]
    [InlineData("managed_attachment_retirements_channel_source_check")]
    [InlineData("managed_attachment_retirements_source_kind_check")]
    public async Task UnknownNamedCanonicalConstraintFailsStartupWithoutChangingReceiptsOrSchema(string name)
    {
        await using var fixture = await Fixture.CreateAsync("channel", ownSchema: true);
        await fixture.RetireAsync();
        var expression = name switch
        {
            "managed_attachment_retirements_channel_source_check" => AttachmentProvenance.ChannelSource,
            "managed_attachment_retirements_source_kind_check" => AttachmentProvenance.SourceKind,
            _ => throw new InvalidOperationException("Unsupported owned provenance constraint.")
        };
        await fixture.ExecuteAsync($"ALTER TABLE managed_attachment_retirements DROP CONSTRAINT {name}; ALTER TABLE managed_attachment_retirements ADD CONSTRAINT {name} CHECK (TRUE);");
        try
        {
            var before = await fixture.SchemaAndReceiptsSnapshotAsync();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
            Assert.Equal("P0001", failure.SqlState);
            Assert.Contains("named retirement provenance constraint has an unknown definition", failure.MessageText, StringComparison.Ordinal);
            Assert.Equal(before, await fixture.SchemaAndReceiptsSnapshotAsync());
            Assert.Equal(0L, await fixture.MigrationScratchCountAsync());
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        }
        finally
        {
            // Restore only this fixture's deliberate schema corruption, even if
            // an assertion fails; later serial fixtures must retain real checks.
            await fixture.ExecuteAsync($"ALTER TABLE managed_attachment_retirements DROP CONSTRAINT {name}; ALTER TABLE managed_attachment_retirements ADD CONSTRAINT {name} CHECK ({expression});");
        }
    }

    [PostgreSqlTheory]
    [InlineData("__harness_retirement_provenance_new")]
    [InlineData("__harness_retirement_provenance_old")]
    public async Task ExistingReservedMigrationConstraintFailsStartupWithoutDeletingItOrChangingReceipts(string name)
    {
        await using var fixture = await Fixture.CreateAsync("channel", ownSchema: true);
        await fixture.RetireAsync();
        if (name is not ("__harness_retirement_provenance_new" or "__harness_retirement_provenance_old"))
            throw new InvalidOperationException("Unsupported owned scratch constraint.");
        await fixture.ExecuteAsync($"ALTER TABLE managed_attachment_retirements ADD CONSTRAINT {name} CHECK (TRUE);");
        try
        {
            var before = await fixture.SchemaAndReceiptsSnapshotAsync();
            var failure = await Assert.ThrowsAsync<PostgresException>(() => TestDatabase.InitializeAsync(fixture.Configuration));
            Assert.Equal("P0001", failure.SqlState);
            Assert.Contains("reserved retirement provenance migration constraint already exists", failure.MessageText, StringComparison.Ordinal);
            Assert.Equal(before, await fixture.SchemaAndReceiptsSnapshotAsync());
            Assert.Equal(1L, await fixture.MigrationScratchCountAsync());
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        }
        finally { await fixture.ExecuteAsync($"ALTER TABLE managed_attachment_retirements DROP CONSTRAINT {name};"); }
    }

    [PostgreSqlFact]
    public async Task UnknownLegacyConstraintDefinitionIsPreservedWithoutChangingExistingReceipts()
    {
        await using var fixture = await Fixture.CreateAsync("channel", ownSchema: true);
        await fixture.RetireAsync();
        await fixture.ExecuteAsync("""
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_check1
                CHECK (native_source_attachment_id IS NULL OR char_length(native_source_attachment_id)>=1);
            """);
        try
        {
            var before = await fixture.SchemaAndReceiptsSnapshotAsync();
            await TestDatabase.InitializeAsync(fixture.Configuration);
            Assert.Equal(before, await fixture.SchemaAndReceiptsSnapshotAsync());
            Assert.Equal(0L, await fixture.MigrationScratchCountAsync());
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        }
        finally
        {
            await fixture.ExecuteAsync("ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_check1;");
        }
    }

    [PostgreSqlFact]
    public async Task NamedCanonicalProvenanceRejectsToolAndOrphanNativeMixWithoutTouchingAnExistingReceipt()
    {
        await using var fixture = await Fixture.CreateAsync("channel");
        await fixture.RetireAsync();
        var before = await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id");
        var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync("""
            INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                source_tool_execution_id,source_channel_event_id,native_source_attachment_id,reason)
            SELECT @extra,@owner,@agent,@conversation,'inbox/'||@extra::text||'/invalid.txt','invalid.txt','inbox',
                byte_length,sha256,@tool,NULL,'preserved-native-id','channel_discarded'
            FROM managed_attachment_retirements WHERE attachment_id=@id;
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal("managed_attachment_retirements_source_kind_check", failure.ConstraintName);
        Assert.Equal(before, await fixture.ScalarAsync<string>("SELECT row_to_json(receipt)::text FROM managed_attachment_retirements receipt WHERE attachment_id=@id"));
    }

    [PostgreSqlTheory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public async Task OrphanNativeIdentityUsesCanonicalOneToFiveHundredCharacterBounds(int length, bool accepted)
    {
        await using var fixture = await Fixture.CreateAsync("channel");
        await fixture.RetireAsync();
        var sql = $"""
            INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                source_channel_event_id,native_source_attachment_id,reason)
            SELECT @extra,@owner,@agent,@conversation,'inbox/'||@extra::text||'/boundary.txt','boundary.txt','inbox',
                byte_length,sha256,NULL,repeat('x',{length}),'channel_discarded'
            FROM managed_attachment_retirements WHERE attachment_id=@id;
            """; // Closed InlineData integers, not boundary/user SQL text.
        if (accepted) await fixture.ExecuteAsync(sql);
        else
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(sql));
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal("managed_attachment_retirements_channel_source_check", failure.ConstraintName);
        }
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalCleanupDoesNotRetainCallerConnectionsWithAOneConnectionPool(bool channel)
    {
        await using var fixture = await Fixture.CreateAsync(channel ? "channel" : "upload", oneConnectionPool: true);
        if (channel)
        {
            using var services = new ServiceCollection().AddSingleton(fixture.Settings.AgentRoots()).BuildServiceProvider();
            var ingress = new ChannelAttachmentIngressService(fixture.Configuration, services, new ChannelAdapterCatalog([]));
            Assert.True(await ingress.DiscardExceptAsync(new(fixture.Copy.OwnerUserId, fixture.Account,
                fixture.Copy.ChannelEventId!.Value, 0), [], CancellationToken.None));
        }
        else
        {
            await fixture.ExecuteAsync("UPDATE message_attachments SET created_at=clock_timestamp()-interval '121 days' WHERE id=@id");
            Assert.Equal(1, await fixture.Store.RemoveAbandonedStagedFilesAsync());
        }
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
        Assert.Equal(0L, (await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId)).PendingManagedCopyRetirements);
    }

    [PostgreSqlFact]
    public async Task FreshIdInsertWhoseFirstSnapshotPrecedesCreatorCommitCannotPublishAfterRetirement()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync("DELETE FROM message_attachments WHERE id=@id");
        var trigger = "zz_harness_retirement_barrier_" + Guid.NewGuid().ToString("N");
        var key = BitConverter.ToInt64(Guid.NewGuid().ToByteArray());
        await fixture.ExecuteAsync($"""
            CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $fixture$
            BEGIN
                IF NEW.id='{fixture.Copy.Id:D}'::uuid AND NEW.original_file_name='collision.txt' THEN
                    PERFORM pg_advisory_xact_lock({key});
                END IF;
                RETURN NEW;
            END $fixture$;
            CREATE TRIGGER {trigger} BEFORE INSERT ON message_attachments
                FOR EACH ROW EXECUTE FUNCTION {trigger}();
            """);
        Task<Exception?>? attempted = null;
        await using var creator = await fixture.OpenAsync();
        await using var creation = await creator.BeginTransactionAsync();
        await using var barrier = await fixture.OpenAsync();
        await using var held = await barrier.BeginTransactionAsync();
        await using var inserting = await fixture.OpenAsync();
        try
        {
            await fixture.InsertCopyAsync(creator); // Uncommitted fresh identity.
            await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", barrier, held))
            { hold.Parameters.AddWithValue("key", key); await hold.ExecuteNonQueryAsync(); }
            attempted = ObserveInsertAsync();
            async Task<Exception?> ObserveInsertAsync()
            {
                try { await fixture.InsertCopyAsync(inserting, "collision.txt"); return null; }
                catch (Exception failure) { return failure; }
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var monitor = await fixture.OpenAsync();
            while (true)
            {
                await using var wait = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid=@waiter
                        AND wait_event_type='Lock' AND @blocker=ANY(pg_blocking_pids(pid)));
                    """, monitor);
                wait.Parameters.AddWithValue("waiter", inserting.ProcessID); wait.Parameters.AddWithValue("blocker", barrier.ProcessID);
                if ((bool)(await wait.ExecuteScalarAsync(deadline.Token))!) break;
                await Task.Delay(20, deadline.Token);
            }
            // The test-only BEFORE barrier is alphabetically after the former
            // production BEFORE guard; it holds an insertion whose first view
            // could not see the creator or its future retirement. No production
            // advisory fence or duplicated namespace check is introduced.
            Assert.False(attempted.IsCompleted);
            await creation.CommitAsync();
            await fixture.RetireAsync();
            await held.CommitAsync();
            var rejected = Assert.IsType<PostgresException>(await attempted);
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejected.SqlState);
            Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
            Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        }
        finally
        {
            await creation.DisposeAsync(); await held.DisposeAsync();
            if (attempted is not null) _ = await attempted;
            await fixture.ExecuteAsync($"DROP TRIGGER {trigger} ON message_attachments; DROP FUNCTION {trigger}();");
        }
    }

    [PostgreSqlFact]
    public async Task ConcurrentRetiredIdentityInsertWaitsForThePrimaryKeyThenRejectsTheFreshJournal()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var retiring = await fixture.OpenAsync();
        await using var transaction = await retiring.BeginTransactionAsync();
        await ManagedAttachmentRetirements.LockOwnerAsync(retiring, transaction, fixture.Copy.OwnerUserId, CancellationToken.None);
        await fixture.LockCopyAsync(retiring, transaction);
        await ManagedAttachmentRetirements.RecordAsync(retiring, transaction, fixture.Copy, "user_deleted", CancellationToken.None);
        await using var inserting = await fixture.OpenAsync();
        var attempted = ObserveInsertAsync();
        async Task<Exception?> ObserveInsertAsync()
        {
            try { await fixture.InsertCopyAsync(inserting); return null; }
            catch (Exception failure) { return failure; }
        }
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var monitor = await fixture.OpenAsync();
            while (true)
            {
                await using var wait = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid=@waiter
                        AND wait_event_type='Lock' AND @blocker=ANY(pg_blocking_pids(pid)));
                    """, monitor);
                wait.Parameters.AddWithValue("waiter", inserting.ProcessID);
                wait.Parameters.AddWithValue("blocker", retiring.ProcessID);
                if ((bool)(await wait.ExecuteScalarAsync(deadline.Token))!) break;
                await Task.Delay(20, deadline.Token);
            }
            Assert.False(attempted.IsCompleted);
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
            await transaction.CommitAsync();
            var rejection = Assert.IsType<PostgresException>(await attempted);
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejection.SqlState);
            Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
            Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
        }
        finally
        {
            await transaction.DisposeAsync();
            _ = await attempted; // Join even if the lock-barrier assertion failed.
        }
    }

    [PostgreSqlTheory]
    [InlineData("before_move")]
    [InlineData("after_absence")]
    [InlineData("after_unlink")]
    public async Task DurableIntentNeverRepeatsAnUnownedPublicNameActionAcrossCrashBoundaries(string state)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RetireAsync();
        await fixture.ExecuteAsync("""
            UPDATE managed_attachment_retirements SET capture_attempt_id=gen_random_uuid(),capture_started_at=clock_timestamp()
            WHERE attachment_id=@id;
            """);
        if (state != "before_move")
        {
            File.Delete(fixture.SourcePath);
            await File.WriteAllBytesAsync(fixture.SourcePath, Fixture.Bytes); // Exact-byte filename ABA, not a hash mismatch oracle.
        }
        if (state == "after_unlink")
            await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET captured_at=clock_timestamp() WHERE attachment_id=@id");
        if (state == "after_unlink")
            Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Settings.AgentRoots(),
                fixture.Copy, explicitReconciliation: false, CancellationToken.None));
        else
        {
            var blocked = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
                fixture.ConnectionString, fixture.Settings.AgentRoots(), fixture.Copy, explicitReconciliation: false, CancellationToken.None));
            Assert.Equal("capture_unconfirmed", blocked.ErrorCode);
            var stillBlocked = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
                fixture.ConnectionString, fixture.Settings.AgentRoots(), fixture.Copy, explicitReconciliation: true,
                CancellationToken.None, confirmMissingCopies: true));
            Assert.Equal("copies_present", stillBlocked.ErrorCode); // A present file is never absence.
        }
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        Assert.False(File.Exists(fixture.QuarantinePath));
    }

    [PostgreSqlFact]
    public async Task ActualMissingCopyConfirmationIsExplicitStrictScopedAndNeverRecapturesLaterFiles()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RetireAsync();
        await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET capture_attempt_id=gen_random_uuid(),capture_started_at=clock_timestamp() WHERE attachment_id=@id");
        File.Delete(fixture.SourcePath);
        await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
            new(fixture.Copy.OwnerUserId, "Absence reconciliation"), fixture.Root.FullName);
        using var client = factory.CreateClient();
        using (var malformed = await client.DeleteAsync(fixture.DeletePath + "?confirmMissingCopies=1"))
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using (var ordinary = await client.DeleteAsync(fixture.DeletePath))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ordinary.StatusCode);
        using (var acknowledged = await client.DeleteAsync(fixture.DeletePath + "?confirmMissingCopies=true"))
            Assert.Equal(HttpStatusCode.NoContent, acknowledged.StatusCode);
        await File.WriteAllBytesAsync(fixture.SourcePath, Fixture.Bytes);
        using (var terminal = await client.DeleteAsync(fixture.DeletePath))
            Assert.Equal(HttpStatusCode.NoContent, terminal.StatusCode);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
    }

    [PostgreSqlFact]
    public async Task ProvenRollbackNeverRemovesTheActiveCopyAndPreservesThePrimary()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.True(await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, fixture.Copy.OwnerUserId, CancellationToken.None));
        await fixture.LockCopyAsync(connection, transaction);
        await ManagedAttachmentRetirements.RecordAsync(connection, transaction, fixture.Copy, "user_deleted", CancellationToken.None);
        var primary = new IOException("Controlled failure before COMMIT dispatch");
        var observed = await Assert.ThrowsAsync<IOException>(() => ManagedAttachmentRetirements.CommitAsync(
            connection, transaction, fixture.ConnectionString, [fixture.Copy], CancellationToken.None,
            _ => Task.FromException(primary)));
        Assert.Same(primary, observed);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        Assert.Equal(1L, await fixture.CountAsync("message_attachments"));
        Assert.Equal(0L, await fixture.CountAsync("managed_attachment_retirements"));
    }

    [PostgreSqlTheory]
    [InlineData("upload")]
    [InlineData("tool")]
    [InlineData("channel")]
    public async Task LostRealCommitAcknowledgementUsesTheExactTerminalReceiptAndNeverRecapturesAReplacement(string source)
    {
        await using var fixture = await Fixture.CreateAsync(source);
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.True(await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, fixture.Copy.OwnerUserId, CancellationToken.None));
        await fixture.LockCopyAsync(connection, transaction);
        await ManagedAttachmentRetirements.RecordAsync(connection, transaction, fixture.Copy, "user_deleted", CancellationToken.None);
        await ManagedAttachmentRetirements.CommitAsync(connection, transaction, fixture.ConnectionString,
            [fixture.Copy], CancellationToken.None, async token =>
            {
                await transaction.CommitAsync(token);
                // A concurrent worker can settle between COMMIT and ACK proof.
                Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Settings.AgentRoots(),
                    fixture.Copy, explicitReconciliation: true, CancellationToken.None));
                throw new IOException("Controlled lost COMMIT acknowledgement");
            });
        Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
        Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(fixture.SourcePath)));
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.SourcePath)!);
        await File.WriteAllTextAsync(fixture.SourcePath, "Independent replacement after capture");
        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Settings.AgentRoots(),
            fixture.Copy, explicitReconciliation: true, CancellationToken.None));
        Assert.Equal("Independent replacement after capture", await File.ReadAllTextAsync(fixture.SourcePath));
        Assert.Equal(0L, (await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId)).PendingManagedCopyRetirements);
    }

    [PostgreSqlFact]
    public async Task UnconfirmedRealCommitRetainsItsCopyAndJournalWithoutBlindUnlink()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, fixture.Copy.OwnerUserId, CancellationToken.None);
        await fixture.LockCopyAsync(connection, transaction);
        await ManagedAttachmentRetirements.RecordAsync(connection, transaction, fixture.Copy, "user_deleted", CancellationToken.None);
        var unavailable = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        { Host = "127.0.0.1", Port = 1, Timeout = 1, SslMode = SslMode.Disable }.ConnectionString;
        var failure = await Assert.ThrowsAsync<AttachmentRetirementUnconfirmedException>(() =>
            ManagedAttachmentRetirements.CommitAsync(connection, transaction, unavailable,
                [fixture.Copy], CancellationToken.None, async token =>
                { await transaction.CommitAsync(token); throw new IOException("Controlled lost acknowledgement"); }));
        Assert.False(failure.RetirementConfirmed);
        Assert.Equal(fixture.Copy.Id, Assert.Single(failure.Copies).Id);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
        Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
        Assert.Equal(1, await fixture.Store.RemoveAbandonedStagedFilesAsync()); // Already-retired copies need not age120days.
    }

    [PostgreSqlFact]
    public async Task ActualDeleteRetiresBeforeCaptureAndAlteredBytesStayInspectableUntilExplicitOwnedReconciliation()
    {
        await using var fixture = await Fixture.CreateAsync();
        await File.WriteAllTextAsync(fixture.SourcePath, "Altered workspace copy");
        await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
            new(fixture.Copy.OwnerUserId, "Retirement fixture"), fixture.Root.FullName);
        using var client = factory.CreateClient();
        using (var response = await client.DeleteAsync(fixture.DeletePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(body.RootElement.GetProperty("stagedRetired").GetBoolean());
            Assert.True(body.RootElement.GetProperty("cleanupPending").GetBoolean());
            Assert.Equal("copy_changed", body.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal(fixture.Copy.QuarantinePath, body.RootElement.GetProperty("quarantinePath").GetString());
        }
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.Equal("Altered workspace copy", await File.ReadAllTextAsync(fixture.QuarantinePath));
        Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
        var status = await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId);
        Assert.Equal(1L, status.PendingManagedCopyRetirements);
        Assert.Equal(1L, status.BlockedManagedCopyRetirements);
        using (var staged = await client.GetAsync($"/api/conversations/{fixture.Copy.ConversationId}/attachments"))
            Assert.Empty((await staged.Content.ReadFromJsonAsync<JsonElement[]>())!);
        using (var preview = await client.GetAsync($"/api/attachments/{fixture.Copy.Id}/preview"))
            Assert.Equal(HttpStatusCode.NotFound, preview.StatusCode);
        await Assert.ThrowsAsync<PostgresException>(fixture.InsertCopyAsync); // Retired-ID revival is forbidden.
        await File.WriteAllTextAsync(fixture.SourcePath, "Independent recreated original");
        using (var retry = await client.DeleteAsync(fixture.DeletePath))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, retry.StatusCode); // No hash bypass or auto replay.
        Assert.Equal("Independent recreated original", await File.ReadAllTextAsync(fixture.SourcePath));
        // Isolated operator analogue: preserve/inspect changed bytes, then remove
        // ONLY the exact private captured fixture. No active user file is touched.
        File.Delete(fixture.QuarantinePath);
        using (var reconciled = await client.DeleteAsync(fixture.DeletePath))
            Assert.Equal(HttpStatusCode.NoContent, reconciled.StatusCode);
        Assert.Equal("Independent recreated original", await File.ReadAllTextAsync(fixture.SourcePath));
    }

    [PostgreSqlFact]
    public async Task PrivateDirectoryFailureHasEightBoundedAutomaticAttemptsAndExplicitRecoveryWithoutReset()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Native attachment retirement requires Linux openat2/renameat2.");
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RetireAsync();
        var privateRoot = Directory.CreateDirectory(Path.Combine(fixture.Root.FullName, ".harness-retirements"));
        File.SetUnixFileMode(privateRoot.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        for (var attempt = 1; attempt <= ManagedAttachmentRetirements.MaxAutomaticAttempts; attempt++)
        {
            await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET available_at=clock_timestamp()-interval '1 second' WHERE attachment_id=@id");
            await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
                fixture.ConnectionString, fixture.Settings.AgentRoots(), fixture.Copy, explicitReconciliation: false, CancellationToken.None));
            Assert.Equal(attempt, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@id"));
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        }
        Assert.False(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Settings.AgentRoots(),
            fixture.Copy, explicitReconciliation: false, CancellationToken.None));
        Assert.Equal(1L, (await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId)).BlockedManagedCopyRetirements);
        File.SetUnixFileMode(privateRoot.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // An operator preserves/inspects the original then captures it safely.
        // Exhausted automatic attempts never retry on their own.
        using (var destination = WorkspaceFileSystem.OpenRetirementDestination(fixture.Root.FullName, fixture.Copy.Id, fixture.Copy.FileName))
        using (var source = WorkspaceFileSystem.OpenParent(fixture.AgentWorkspace, fixture.Copy.WorkspacePath, false))
            Assert.True(source.TryMoveTo(destination));
        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Settings.AgentRoots(),
            fixture.Copy, explicitReconciliation: true, CancellationToken.None));
        Assert.Equal(8, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@id"));
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.Equal(0L, (await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId)).PendingManagedCopyRetirements);
    }

    // A definite failure before the original is touched (here an unusable private directory; for a remote project's copy it
    // was a quarantine on another mount) leaves no capture intent behind, without needing a release: once corrected, the next
    // automatic attempt captures and finishes instead of blocking the copy as capture_unconfirmed for good.
    [PostgreSqlFact]
    public async Task AFailureBeforeTheCaptureIntentLeavesNoneSoALaterAttemptFinishes()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Native attachment retirement requires Linux openat2/renameat2.");
        await using var fixture = await Fixture.CreateAsync(project: Guid.NewGuid());
        await fixture.RetireAsync();
        var privateRoot = Directory.CreateDirectory(Path.Combine(fixture.Root.FullName, ".harness-retirements"));
        File.SetUnixFileMode(privateRoot.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        var failed = await Assert.ThrowsAsync<AttachmentRetirementCleanupException>(() => ManagedAttachmentRetirements.CleanupAsync(
            fixture.ConnectionString, fixture.Roots, fixture.Copy, explicitReconciliation: false, CancellationToken.None));
        Assert.Equal("cleanup_unavailable", failed.ErrorCode);
        Assert.True(await fixture.ScalarAsync<bool>("SELECT capture_attempt_id IS NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));

        File.SetUnixFileMode(privateRoot.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await fixture.ExecuteAsync("UPDATE managed_attachment_retirements SET available_at=clock_timestamp()-interval '1 second' WHERE attachment_id=@id");
        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Roots, fixture.Copy,
            explicitReconciliation: false, CancellationToken.None));
        Assert.False(File.Exists(fixture.SourcePath));
        Assert.False(File.Exists(fixture.QuarantinePath));
        Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT automatic_attempts FROM managed_attachment_retirements WHERE attachment_id=@id"));
        Assert.True(await fixture.ScalarAsync<bool>("SELECT completed_at IS NOT NULL FROM managed_attachment_retirements WHERE attachment_id=@id"));
    }

    [PostgreSqlFact]
    public async Task RestartCleanupSurvivesParentDeletionAndDoesNotRecreateTheAgentWorkspace()
    {
        await using var fixture = await Fixture.CreateAsync("channel");
        await fixture.RetireAsync();
        await fixture.ExecuteAsync("DELETE FROM users WHERE id=@owner");
        Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
        Directory.Delete(fixture.AgentWorkspace, recursive: true); // Exact isolated fixture, not production.
        Assert.True(await ManagedAttachmentRetirements.CleanupAsync(fixture.ConnectionString, fixture.Settings.AgentRoots(),
            fixture.Copy, explicitReconciliation: false, CancellationToken.None));
        Assert.False(Directory.Exists(fixture.AgentWorkspace));
        Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements")); // Terminal proof remains.
    }

    [PostgreSqlFact]
    public async Task ActualChannelDiscardPreservesGenerationAuthorityAndUsesDurableRetirement()
    {
        await using var fixture = await Fixture.CreateAsync("channel");
        await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
            new(fixture.Copy.OwnerUserId, "Channel retirement"), fixture.Root.FullName);
        using var client = factory.CreateClient();
        var ingress = new ChannelAttachmentIngressService(factory.Services.GetRequiredService<IConfiguration>(),
            factory.Services, new ChannelAdapterCatalog([]));
        Assert.False(await ingress.DiscardExceptAsync(new(fixture.Copy.OwnerUserId, fixture.Account,
            fixture.Copy.ChannelEventId!.Value, 1), [], CancellationToken.None));
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
        Assert.True(await ingress.DiscardExceptAsync(new(fixture.Copy.OwnerUserId, fixture.Account,
            fixture.Copy.ChannelEventId.Value, 0), [], CancellationToken.None));
        Assert.Equal(0L, await fixture.CountAsync("message_attachments"));
        Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
        Assert.False(File.Exists(fixture.SourcePath));
    }

    [PostgreSqlTheory]
    [InlineData("run")]
    [InlineData("tool")]
    [InlineData("channel")]
    public async Task EligibilityStatusAndCleanupAgreeForActiveOwnedSources(string active)
    {
        await using var fixture = await Fixture.CreateAsync(active == "channel" ? "channel" : "tool");
        await fixture.ExecuteAsync("UPDATE message_attachments SET created_at=clock_timestamp()-interval '121 days' WHERE id=@id");
        var sql = active switch
        {
            "run" => "UPDATE runs SET status='running',completed_at=NULL WHERE id=@run",
            "tool" => "UPDATE tool_executions SET status='running',completed_at=NULL,exit_code=NULL,provider_result_content=NULL WHERE id=@tool",
            _ => "UPDATE channel_inbound_events SET status='received' WHERE id=@event"
        };
        await fixture.ExecuteAsync(sql);
        Assert.Equal(0L, (await fixture.Store.GetStatusAsync(fixture.Copy.OwnerUserId)).EligibleStagedFileCount);
        Assert.Equal(0, await fixture.Store.RemoveAbandonedStagedFilesAsync());
        Assert.Equal(1L, await fixture.CountAsync("message_attachments"));
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
    }

    [PostgreSqlFact]
    public async Task RepeatInitializationPreservesPendingReceiptAndRejectsInvalidJournalTuples()
    {
        await using var fixture = await Fixture.CreateAsync(ownSchema: true);
        await fixture.RetireAsync();
        await TestDatabase.InitializeAsync(fixture.Configuration);
        Assert.Equal(1L, await fixture.CountAsync("managed_attachment_retirements"));
        var error = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync(
            "UPDATE managed_attachment_retirements SET automatic_attempts=9 WHERE attachment_id=@id"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.SourcePath));
    }

    private sealed class Fixture(string cs, IConfiguration configuration, DirectoryInfo root,
        ManagedAttachmentRetirement copy, Guid run, Guid tool, Guid channelEvent, Guid account,
        Guid? project = null, string? ownedSchema = null) : IAsyncDisposable
    {
        internal static readonly byte[] Bytes = Encoding.UTF8.GetBytes("Retirement fixture 🌄");
        internal string ConnectionString => cs;
        internal IConfiguration Configuration => configuration;
        internal DirectoryInfo Root => root;
        internal ManagedAttachmentRetirement Copy => copy;
        internal Guid Account => account;
        // A coding conversation's copies live in its worktree, under .harness/.
        internal string AgentWorkspace => project is { } projectId
            ? Path.Combine(OwnerRoot, "projects", projectId.ToString("D"), "worktrees", copy.ConversationId.ToString("D"))
            : Path.Combine(OwnerRoot, copy.AgentId.ToString("D"));
        // The quarantine stays at the managed root, outside every owner's tree.
        private string OwnerRoot => Path.Combine(root.FullName, WorkspaceSettings.UsersDirectory, copy.OwnerUserId.ToString("D"));
        internal ExecutionRootResolver Roots
        {
            get
            {
                var source = new TestCodingRoots();
                if (project is { } projectId) source.Bindings[copy.ConversationId] = new(projectId, copy.ConversationId, CodingMode.Plan);
                return new(Settings, source);
            }
        }
        internal string SourcePath => Path.Combine(AgentWorkspace, copy.WorkspacePath);
        internal string QuarantinePath => Path.Combine(root.FullName, copy.QuarantinePath);
        internal string DeletePath => $"/api/conversations/{copy.ConversationId}/attachments/{copy.Id}";
        internal WorkspaceSettings Settings => TestWorkspaces.Create(root.FullName);
        internal StorageGovernanceStore Store => new(cs, Settings.AgentRoots(), TimeProvider.System);

        internal static async Task<Fixture> CreateAsync(string source = "upload", bool oneConnectionPool = false,
            Guid? project = null, bool ownSchema = false)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            // A test that rewrites this table's constraints does it where no other test inserts receipts.
            var ownedSchema = ownSchema ? "harness_retirement_" + Guid.NewGuid().ToString("N") : null;
            if (ownedSchema is not null)
            {
                await using var administrative = new NpgsqlConnection(cs);
                await administrative.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{ownedSchema}\"", administrative);
                await create.ExecuteNonQueryAsync();
                cs = new NpgsqlConnectionStringBuilder(cs) { SearchPath = $"{ownedSchema},public" }.ConnectionString;
            }
            if (oneConnectionPool)
                cs = new NpgsqlConnectionStringBuilder(cs)
                { Pooling = true, MaxPoolSize = 1, Timeout = 2, ApplicationName = "retirement-pool-" + Guid.NewGuid().ToString("N") }.ConnectionString;
            var configuration = PostgresTestSupport.Configuration(cs, $"retirement-{Guid.NewGuid():N}", "Retirement fixture");
            CurrentUser owner;
            // Until the fixture exists, its disposal cannot drop the owned schema: a failed initialization drops it here.
            try { owner = await TestDatabase.InitializeAsync(configuration); }
            catch when (ownedSchema is not null)
            {
                await using var administrative = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await administrative.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{ownedSchema}\" CASCADE", administrative);
                await drop.ExecuteNonQueryAsync();
                throw;
            }
            var root = Directory.CreateTempSubdirectory("harness-retirement-");
            var id = Guid.NewGuid(); var agent = Guid.NewGuid(); var conversation = Guid.NewGuid();
            var run = Guid.NewGuid(); var tool = Guid.NewGuid(); var channelEvent = Guid.NewGuid(); var account = Guid.NewGuid();
            var copy = new ManagedAttachmentRetirement(id, owner.Id, agent, conversation,
                $"{ExecutionRootLayout.ManagedAreaDirectory(project is not null, source == "tool" ? "outbox" : "inbox")}/{id:D}/fixture.txt",
                "fixture.txt", Bytes.LongLength,
                SHA256.HashData(Bytes), source == "tool" ? tool : null, source == "channel" ? channelEvent : null,
                source == "channel" ? "retirement-native-file" : null);
            var fixture = new Fixture(cs, configuration, root, copy, run, tool, channelEvent, account, project, ownedSchema);
            try
            {
                await fixture.ExecuteAsync("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Retirement','Policy');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Retirement');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                        VALUES(@run,@owner,@conversation,'succeeded',now(),now());
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,
                        provider_result_content,exit_code,requested_at,started_at,completed_at)
                        VALUES(@tool,@owner,@agent,@conversation,@run,1,0,'retirement',@tool,'attach_file','{}','retirement',
                            'succeeded','Canonical fixture',0,now(),now(),now());
                    INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state)
                        VALUES(@account,@owner,'Retirement','fixture','not_required');
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,
                        native_conversation_id,native_user_id,native_message_id,content,status)
                        VALUES(@event,@owner,@account,'retirement','message','group','room','user','message','Fixture','ignored');
                    """);
                Directory.CreateDirectory(Path.GetDirectoryName(fixture.SourcePath)!);
                await File.WriteAllBytesAsync(fixture.SourcePath, Bytes);
                await fixture.InsertCopyAsync();
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        internal async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(cs);
            try { await connection.OpenAsync(); return connection; }
            catch { await connection.DisposeAsync(); throw; }
        }
        internal async Task ExecuteAsync(string sql)
        {
            await using var connection = await OpenAsync();
            await using var command = Command(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
        internal Task InstallLegacyProvenanceChecksAsync() => ExecuteAsync("""
            ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_channel_source_check;
            ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_source_kind_check;
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_check1
                CHECK ((source_channel_event_id IS NULL AND native_source_attachment_id IS NULL)
                    OR (source_channel_event_id IS NOT NULL AND native_source_attachment_id IS NOT NULL));
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT managed_attachment_retirements_check2
            CHECK (source_tool_execution_id IS NULL OR source_channel_event_id IS NULL);
            """);
        internal Task<string> SchemaAndReceiptsSnapshotAsync() => ScalarAsync<string>("""
            SELECT json_build_object(
                'constraints',(SELECT json_agg(row_to_json(constraint_row) ORDER BY conname,oid)
                    FROM pg_constraint constraint_row WHERE conrelid='managed_attachment_retirements'::regclass),
                'receipts',(SELECT json_agg(row_to_json(receipt) ORDER BY attachment_id)
                    FROM managed_attachment_retirements receipt WHERE owner_user_id=@owner))::text;
            """);
        internal Task<long> PathMigrationScratchCountAsync() => ScalarAsync<long>("""
            SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass
                AND conname IN ('__harness_retirement_path_new','__harness_retirement_path_old');
            """);
        internal Task<long> MigrationScratchCountAsync() => ScalarAsync<long>("""
            SELECT count(*) FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass
                AND conname IN ('__harness_retirement_provenance_new','__harness_retirement_provenance_old');
            """);
        internal async Task InsertCopyAsync()
        {
            await using var connection = await OpenAsync();
            await InsertCopyAsync(connection);
        }
        internal async Task InsertCopyAsync(NpgsqlConnection connection, string fileName = "fixture.txt")
        {
            await using var command = Command("""
                INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,original_file_name,
                    kind,media_type,byte_length,sha256,content,workspace_relative_path,source_tool_execution_id,
                    source_channel_event_id,native_source_attachment_id)
                VALUES(@id,@owner,@agent,@conversation,@name,'file','text/plain',@length,@hash,@content,@path,@source_tool,@source_event,@native);
                """, connection);
            command.Parameters.AddWithValue("length", copy.ByteLength); command.Parameters.AddWithValue("hash", copy.Sha256);
            command.Parameters.AddWithValue("content", Bytes);
            command.Parameters.AddWithValue("name", fileName);
            command.Parameters.AddWithValue("path", copy.WorkspacePath.Replace("fixture.txt", fileName, StringComparison.Ordinal));
            command.Parameters.Add("source_tool", NpgsqlDbType.Uuid).Value = (object?)copy.ToolExecutionId ?? DBNull.Value;
            command.Parameters.Add("source_event", NpgsqlDbType.Uuid).Value = (object?)copy.ChannelEventId ?? DBNull.Value;
            command.Parameters.Add("native", NpgsqlDbType.Text).Value = (object?)copy.NativeAttachmentId ?? DBNull.Value;
            await command.ExecuteNonQueryAsync();
        }
        internal async Task LockCopyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            await using var command = Command("SELECT id FROM message_attachments WHERE id=@id FOR UPDATE", connection, transaction);
            Assert.NotNull(await command.ExecuteScalarAsync());
        }
        internal async Task RetireAsync()
        {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await ManagedAttachmentRetirements.LockOwnerAsync(connection, transaction, copy.OwnerUserId, CancellationToken.None);
            await LockCopyAsync(connection, transaction);
            await ManagedAttachmentRetirements.RecordAsync(connection, transaction, copy, "user_deleted", CancellationToken.None);
            await ManagedAttachmentRetirements.CommitAsync(connection, transaction, cs, [copy], CancellationToken.None);
        }
        internal Task<long> CountAsync(string table) => ScalarAsync<long>(
            table == "message_attachments" ? "SELECT count(*) FROM message_attachments WHERE id=@id"
                : "SELECT count(*) FROM managed_attachment_retirements WHERE attachment_id=@id");
        internal async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = await OpenAsync();
            await using var command = Command(sql, connection);
            return (T)(await command.ExecuteScalarAsync())!;
        }
        private NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction = null)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in new[] { ("id", copy.Id), ("extra", Guid.NewGuid()), ("owner", copy.OwnerUserId), ("agent", copy.AgentId),
                ("conversation", copy.ConversationId), ("run", run), ("tool", tool), ("event", channelEvent), ("account", account) })
                command.Parameters.AddWithValue(name, value);
            return command;
        }
        public async ValueTask DisposeAsync()
        {
            // Explicit fixture cleanup, not production FK cascade/repair.
            try { await ExecuteAsync("DELETE FROM managed_attachment_retirements WHERE owner_user_id=@owner"); }
            finally
            {
                try
                {
                    if (ownedSchema is not null) await ExecuteAsync($"DROP SCHEMA \"{ownedSchema}\" CASCADE");
                    else await PostgresTestSupport.DeleteUsers(cs, copy.OwnerUserId);
                }
                finally { root.Delete(recursive: true); }
            }
        }
    }
}
