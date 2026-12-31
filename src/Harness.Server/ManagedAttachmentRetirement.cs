using System.Data.Common;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

internal sealed record ManagedAttachmentRetirement(
    Guid Id, Guid OwnerUserId, Guid AgentId, Guid ConversationId, string WorkspacePath,
    string FileName, long ByteLength, byte[] Sha256, Guid? ToolExecutionId,
    Guid? ChannelEventId, string? NativeAttachmentId, long? ChannelSourceMutationRevision = null)
{
    // Relative to the managed root, or for a remote project's copy to its share's worktrees directory (RetirementQuarantines).
    internal string QuarantinePath => $"{WorkspaceFileSystem.RetirementDirectoryName}/{Id:D}/{FileName}";
    internal static ManagedAttachmentRetirement Read(DbDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetGuid(offset + 2), reader.GetGuid(offset + 3),
        reader.GetString(offset + 4), reader.GetString(offset + 5), reader.GetInt64(offset + 6), reader.GetFieldValue<byte[]>(offset + 7),
        reader.IsDBNull(offset + 8) ? null : reader.GetGuid(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetGuid(offset + 9),
        reader.IsDBNull(offset + 10) ? null : reader.GetString(offset + 10));
    internal static ManagedAttachmentRetirement ReadReceipt(DbDataReader reader, int offset = 0) =>
        Read(reader, offset) with { ChannelSourceMutationRevision = reader.IsDBNull(offset + 11) ? null : reader.GetInt64(offset + 11) };
}

internal sealed class AttachmentRetirementUnconfirmedException(
    IReadOnlyList<ManagedAttachmentRetirement> copies, Exception failure, bool retirementConfirmed = false)
    : IOException("Staged attachment retirement acknowledgement is unavailable; managed copies remain retained. " +
        "Reconcile the exact attachment IDs before repeating the operation.", failure)
{
    internal IReadOnlyList<ManagedAttachmentRetirement> Copies { get; } = copies;
    internal bool RetirementConfirmed { get; } = retirementConfirmed;
}

internal sealed class AttachmentRetirementCleanupException(ManagedAttachmentRetirement copy, string errorCode,
    Exception? failure = null, string? quarantinePath = null)
    : IOException($"Staged attachment {copy.Id:D} is durably retired, but physical cleanup is pending ({errorCode}). " +
        $"Inspect original '{copy.WorkspacePath}' and private quarantine '{quarantinePath ?? copy.QuarantinePath}' before explicit reconciliation.", failure)
{
    internal ManagedAttachmentRetirement Copy { get; } = copy;
    internal string ErrorCode { get; } = errorCode;
    /// <summary>The private quarantine relative to the managed root (<see cref="RetirementQuarantines"/>).</summary>
    internal string QuarantinePath { get; } = quarantinePath ?? copy.QuarantinePath;
}

/// <summary>
/// Where one copy's private quarantine is. Capture is a rename, and a rename never crosses a mount, so a copy goes to the
/// service-private <c>.harness-retirements</c> in the managed root, outside every owner's tree, when it is on that mount,
/// and otherwise to <c>worktrees/.harness-retirements</c> on its own mount: a remote project's share is mounted at its
/// project directory (docs/remote-storage.md), so its worktrees can reach nothing else. That directory follows the
/// publication staging beside it: a sibling of every worktree that no sandbox policy grants. Lookups check the managed
/// root's first, so a copy an operator placed there is still found.
/// </summary>
internal sealed class RetirementQuarantines : IDisposable
{
    private readonly WorkspaceSettings _workspaces;
    private readonly ManagedAttachmentRetirement _copy;
    private readonly WorkspaceFileSystem.DirectoryHandle _local;
    private readonly WorkspaceFileSystem.DirectoryHandle? _share;
    private readonly string? _shareRoot;

    private RetirementQuarantines(WorkspaceSettings workspaces, ManagedAttachmentRetirement copy,
        WorkspaceFileSystem.DirectoryHandle local, WorkspaceFileSystem.DirectoryHandle? share, string? shareRoot)
    {
        _workspaces = workspaces; _copy = copy; _local = local; _share = share; _shareRoot = shareRoot;
        Path = shareRoot is null ? copy.QuarantinePath
            : $"{System.IO.Path.GetRelativePath(workspaces.ManagedRootPath, shareRoot)}/{copy.QuarantinePath}";
    }

    /// <summary>The capture destination, relative to the managed root.</summary>
    internal string Path { get; }

    /// <summary>The quarantines of a copy whose root is in <paramref name="project"/> (a worktree), or an agent workspace.</summary>
    internal static RetirementQuarantines Open(WorkspaceSettings workspaces, ManagedAttachmentRetirement copy, Guid? project)
    {
        var local = WorkspaceFileSystem.OpenRetirementDestination(workspaces.ManagedRootPath, copy.Id, copy.FileName);
        try
        {
            if (project is not { } projectId) return new(workspaces, copy, local, null, null);
            using var worktrees = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(copy.OwnerUserId),
                [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.WorktreesDirectory]);
            if (worktrees.MountId() == local.MountId()) return new(workspaces, copy, local, null, null);
            var share = worktrees.OpenShareRetirementDestination(copy.Id, copy.FileName);
            return new(workspaces, copy, local, share, System.IO.Path.Combine(workspaces.OwnerRoot(copy.OwnerUserId),
                ExecutionRootLayout.ProjectRelativePath(projectId), ExecutionRootLayout.WorktreesDirectory));
        }
        catch { local.Dispose(); throw; }
    }

    /// <summary>The quarantine holding the copy, or null.</summary>
    internal (WorkspaceFileSystem.DirectoryHandle Directory, string Path)? Holding() =>
        _local.EntryExists() ? (_local, _copy.QuarantinePath)
        : _share is not null && _share.EntryExists() ? (_share, Path) : null;

    /// <summary>The destination on the original's own mount; a layout where none is refuses before anything moves.</summary>
    internal WorkspaceFileSystem.DirectoryHandle CaptureTarget(WorkspaceFileSystem.DirectoryHandle source)
    {
        var target = _share ?? _local;
        if (source.MountId() != target.MountId())
            throw new IOException("The managed copy is on another mount than its retirement quarantine, which is not a supported storage layout; nothing was moved.");
        return target;
    }

    /// <summary>Asks a share's server for both quarantine directories, so a later <see cref="Holding"/> sees its current entries.</summary>
    internal void Revalidate()
    {
        _local.Revalidate();
        _share?.Revalidate();
    }

    /// <summary>Removes the private copy and its empty directory from every quarantine; false when one could not be.</summary>
    internal bool TryRemove() =>
        WorkspaceFileSystem.TryDeleteFileAndEmptyParent(_copy.QuarantinePath, _workspaces.ManagedRootPath)
        & (_shareRoot is null || WorkspaceFileSystem.TryDeleteFileAndEmptyParent(_copy.QuarantinePath, _shareRoot));

    public void Dispose()
    {
        _local.Dispose();
        _share?.Dispose();
    }
}

internal static class ManagedAttachmentRetirements
{
    internal const int MaxAutomaticAttempts = 8;
    internal const string Columns = "id, owner_user_id, agent_id, conversation_id, workspace_relative_path, original_file_name, byte_length, sha256, source_tool_execution_id, source_channel_event_id, native_source_attachment_id";
    internal const string ReceiptColumns = "attachment_id, owner_user_id, agent_id, conversation_id, workspace_relative_path, original_file_name, byte_length, sha256, source_tool_execution_id, source_channel_event_id, native_source_attachment_id,channel_source_mutation_revision";
    internal const int ReceiptColumnCount = 12;
    // Agent workspaces keep managed areas at the root; worktrees under .harness/.
    private const string PathCheck = "workspace_relative_path IN (managed_area||'/'||attachment_id::text||'/'||original_file_name, '.harness/'||managed_area||'/'||attachment_id::text||'/'||original_file_name)";
    private const string SourceGenerationCheck = "channel_source_mutation_revision IS NULL OR (channel_source_mutation_revision>=0 AND source_channel_event_id IS NOT NULL AND reason='channel_discarded')";

    // No parent FK: retirement owns only derived filesystem cleanup, not active
    // content, and must survive parent/account/user deletion until settled.
    internal const string SchemaSql = $"""
        CREATE TABLE IF NOT EXISTS managed_attachment_retirements (
            attachment_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            workspace_relative_path text NOT NULL,
            original_file_name text NOT NULL CHECK (original_file_name=btrim(original_file_name)
                AND char_length(original_file_name) BETWEEN 1 AND 255
                AND octet_length(original_file_name)<=240
                AND strpos(original_file_name,'/')=0 AND strpos(original_file_name,E'\\')=0
                AND original_file_name NOT IN ('.','..') AND original_file_name !~ '[[:cntrl:]]'),
            managed_area text NOT NULL CHECK (managed_area IN ('inbox','outbox')),
            byte_length bigint NOT NULL CONSTRAINT managed_attachment_retirements_byte_length_check CHECK (byte_length BETWEEN 0 AND 268435456),
            sha256 bytea NOT NULL CHECK (octet_length(sha256)=32),
            source_tool_execution_id uuid,
            source_channel_event_id uuid,
            native_source_attachment_id text,
            channel_source_mutation_revision bigint,
            reason text NOT NULL CHECK (reason IN ('user_deleted','channel_discarded','abandoned')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            capture_attempt_id uuid,
            capture_started_at timestamptz,
            captured_at timestamptz,
            completed_at timestamptz,
            automatic_attempts integer NOT NULL DEFAULT 0 CHECK (automatic_attempts BETWEEN 0 AND 8),
            last_error_code text CHECK (last_error_code IN ('copy_changed','copy_not_regular','workspace_unavailable','cleanup_unavailable','active_attachment','capture_unconfirmed')),
            CONSTRAINT managed_attachment_retirements_path_check CHECK ({PathCheck}),
            CONSTRAINT managed_attachment_retirements_channel_source_check CHECK ({AttachmentProvenance.ChannelSource}),
            CONSTRAINT managed_attachment_retirements_source_kind_check CHECK ({AttachmentProvenance.SourceKind}),
            CONSTRAINT managed_attachment_retirements_source_generation_check CHECK ({SourceGenerationCheck}),
            CONSTRAINT managed_attachment_retirements_capture_intent_check CHECK ((capture_attempt_id IS NULL AND capture_started_at IS NULL) OR (capture_attempt_id IS NOT NULL AND capture_started_at IS NOT NULL)),
            CONSTRAINT managed_attachment_retirements_capture_attempt_check CHECK (capture_attempt_id IS NULL OR capture_attempt_id<>'00000000-0000-0000-0000-000000000000'::uuid),
            CONSTRAINT managed_attachment_retirements_captured_check CHECK (captured_at IS NULL OR capture_started_at IS NOT NULL),
            CONSTRAINT managed_attachment_retirements_completed_check CHECK (completed_at IS NULL OR captured_at IS NOT NULL)
        );
        -- Historical NULL means unknown cleanup-operation generation; never
        -- infer it from the source's newer payload or the old copy's creation.
        ALTER TABLE managed_attachment_retirements ADD COLUMN IF NOT EXISTS channel_source_mutation_revision bigint;
        DO $retirement_generation$
        DECLARE actual record; canonical record;
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_attribute WHERE attrelid='managed_attachment_retirements'::regclass
                AND attname='channel_source_mutation_revision' AND NOT attisdropped AND atttypid='bigint'::regtype
                AND NOT attnotnull AND NOT atthasdef) THEN
                RAISE EXCEPTION 'retirement cleanup-operation generation has an incompatible canonical column';
            END IF;
            IF EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='managed_attachment_retirements'::regclass
                AND conname='__harness_retirement_generation_check') THEN
                RAISE EXCEPTION 'reserved retirement generation migration constraint already exists';
            END IF;
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT __harness_retirement_generation_check
                CHECK ({SourceGenerationCheck}) NOT VALID;
            SELECT oid,contype,conkey,conbin,convalidated INTO actual FROM pg_constraint
                WHERE conrelid='managed_attachment_retirements'::regclass AND conname='managed_attachment_retirements_source_generation_check';
            SELECT contype,conkey,conbin INTO STRICT canonical FROM pg_constraint
                WHERE conrelid='managed_attachment_retirements'::regclass AND conname='__harness_retirement_generation_check';
            IF actual.oid IS NOT NULL THEN
                IF actual.contype<>canonical.contype OR actual.conkey IS DISTINCT FROM canonical.conkey
                    OR actual.conbin IS DISTINCT FROM canonical.conbin THEN
                    RAISE EXCEPTION 'named retirement cleanup-operation generation constraint has an unknown definition';
                END IF;
                ALTER TABLE managed_attachment_retirements DROP CONSTRAINT __harness_retirement_generation_check;
                IF NOT actual.convalidated THEN ALTER TABLE managed_attachment_retirements
                    VALIDATE CONSTRAINT managed_attachment_retirements_source_generation_check; END IF;
            ELSE
                ALTER TABLE managed_attachment_retirements RENAME CONSTRAINT __harness_retirement_generation_check
                    TO managed_attachment_retirements_source_generation_check;
                ALTER TABLE managed_attachment_retirements VALIDATE CONSTRAINT managed_attachment_retirements_source_generation_check;
            END IF;
        END $retirement_generation$;
        DO $retirement_provenance$
        DECLARE definition record; canonical record; legacy record; actual record;
            target regclass := 'managed_attachment_retirements'::regclass;
        BEGIN
            FOR definition IN SELECT * FROM (VALUES
                ('managed_attachment_retirements_check1',
                 '(source_channel_event_id IS NULL AND native_source_attachment_id IS NULL) OR (source_channel_event_id IS NOT NULL AND native_source_attachment_id IS NOT NULL)',
                 'managed_attachment_retirements_channel_source_check', '{AttachmentProvenance.ChannelSource}'),
                ('managed_attachment_retirements_check2',
                 'source_tool_execution_id IS NULL OR source_channel_event_id IS NULL',
                 'managed_attachment_retirements_source_kind_check', '{AttachmentProvenance.SourceKind}')
            ) mapping(legacy_name,legacy_expression,canonical_name,canonical_expression)
            LOOP
                IF EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid=target AND conname IN (
                    '__harness_retirement_provenance_new','__harness_retirement_provenance_old')) THEN
                    RAISE EXCEPTION 'reserved retirement provenance migration constraint already exists';
                END IF;
                -- Compile both exact authored expressions against this table:
                -- compare parsed trees/types/attnums, never guessed SQL substrings.
                EXECUTE format('ALTER TABLE %s ADD CONSTRAINT __harness_retirement_provenance_new CHECK (%s) NOT VALID',target,definition.canonical_expression);
                EXECUTE format('ALTER TABLE %s ADD CONSTRAINT __harness_retirement_provenance_old CHECK (%s) NOT VALID',target,definition.legacy_expression);
                SELECT contype,conkey,conbin INTO STRICT canonical FROM pg_constraint
                    WHERE conrelid=target AND conname='__harness_retirement_provenance_new';
                SELECT contype,conkey,conbin INTO STRICT legacy FROM pg_constraint
                    WHERE conrelid=target AND conname='__harness_retirement_provenance_old';
                SELECT oid,contype,conkey,conbin,convalidated INTO actual FROM pg_constraint
                    WHERE conrelid=target AND conname=definition.canonical_name;
                IF actual.oid IS NOT NULL THEN
                    IF actual.contype<>canonical.contype OR actual.conkey IS DISTINCT FROM canonical.conkey
                        OR actual.conbin IS DISTINCT FROM canonical.conbin THEN
                        RAISE EXCEPTION 'named retirement provenance constraint has an unknown definition: %',definition.canonical_name;
                    END IF;
                    EXECUTE format('ALTER TABLE %s DROP CONSTRAINT __harness_retirement_provenance_new',target);
                    IF NOT actual.convalidated THEN
                        EXECUTE format('ALTER TABLE %s VALIDATE CONSTRAINT %I',target,definition.canonical_name);
                    END IF;
                ELSE
                    EXECUTE format('ALTER TABLE %s RENAME CONSTRAINT __harness_retirement_provenance_new TO %I',target,definition.canonical_name);
                    EXECUTE format('ALTER TABLE %s VALIDATE CONSTRAINT %I',target,definition.canonical_name);
                END IF;
                SELECT oid,contype,conkey,conbin INTO actual FROM pg_constraint
                    WHERE conrelid=target AND conname=definition.legacy_name;
                IF actual.oid IS NOT NULL AND actual.contype=legacy.contype AND actual.conkey=legacy.conkey AND actual.conbin=legacy.conbin THEN
                    EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I',target,definition.legacy_name);
                END IF;
                EXECUTE format('ALTER TABLE %s DROP CONSTRAINT __harness_retirement_provenance_old',target);
            END LOOP;
        END $retirement_provenance$;
        DO $retirement_path$
        DECLARE canonical record; legacy record; actual record;
            target regclass := 'managed_attachment_retirements'::regclass;
        BEGIN
            IF EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid=target AND conname IN (
                '__harness_retirement_path_new','__harness_retirement_path_old')) THEN
                RAISE EXCEPTION 'reserved retirement path migration constraint already exists';
            END IF;
            -- Worktree roots keep managed areas under .harness/ (exec roots).
            -- Replace only the exact previous root-level-only definition.
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT __harness_retirement_path_new
                CHECK ({PathCheck}) NOT VALID;
            ALTER TABLE managed_attachment_retirements ADD CONSTRAINT __harness_retirement_path_old
                CHECK (workspace_relative_path=managed_area||'/'||attachment_id::text||'/'||original_file_name) NOT VALID;
            SELECT contype,conkey,conbin INTO STRICT canonical FROM pg_constraint
                WHERE conrelid=target AND conname='__harness_retirement_path_new';
            SELECT contype,conkey,conbin INTO STRICT legacy FROM pg_constraint
                WHERE conrelid=target AND conname='__harness_retirement_path_old';
            SELECT oid,contype,conkey,conbin,convalidated INTO actual FROM pg_constraint
                WHERE conrelid=target AND conname='managed_attachment_retirements_path_check';
            IF actual.oid IS NOT NULL AND actual.contype=canonical.contype AND actual.conkey=canonical.conkey
                AND actual.conbin=canonical.conbin THEN
                ALTER TABLE managed_attachment_retirements DROP CONSTRAINT __harness_retirement_path_new;
                IF NOT actual.convalidated THEN ALTER TABLE managed_attachment_retirements
                    VALIDATE CONSTRAINT managed_attachment_retirements_path_check; END IF;
            ELSIF actual.oid IS NULL OR (actual.contype=legacy.contype AND actual.conkey=legacy.conkey
                AND actual.conbin=legacy.conbin) THEN
                IF actual.oid IS NOT NULL THEN ALTER TABLE managed_attachment_retirements
                    DROP CONSTRAINT managed_attachment_retirements_path_check; END IF;
                ALTER TABLE managed_attachment_retirements RENAME CONSTRAINT __harness_retirement_path_new
                    TO managed_attachment_retirements_path_check;
                ALTER TABLE managed_attachment_retirements VALIDATE CONSTRAINT managed_attachment_retirements_path_check;
            ELSE
                RAISE EXCEPTION 'named retirement path constraint has an unknown definition';
            END IF;
            -- Tables created before the check was named carry the same legacy
            -- expression under PostgreSQL's generated table-check name.
            SELECT oid,contype,conkey,conbin INTO actual FROM pg_constraint
                WHERE conrelid=target AND conname='managed_attachment_retirements_check';
            IF actual.oid IS NOT NULL AND actual.contype=legacy.contype AND actual.conkey=legacy.conkey
                AND actual.conbin=legacy.conbin THEN
                ALTER TABLE managed_attachment_retirements DROP CONSTRAINT managed_attachment_retirements_check;
            END IF;
            ALTER TABLE managed_attachment_retirements DROP CONSTRAINT __harness_retirement_path_old;
        END $retirement_path$;
        -- Retention visits one owner at a time (StorageGovernance), so both of its indexes lead with the owner.
        CREATE INDEX IF NOT EXISTS managed_attachment_retirements_owner_due_idx
            ON managed_attachment_retirements(owner_user_id,available_at,created_at,attachment_id)
            WHERE completed_at IS NULL AND automatic_attempts<8 AND (last_error_code IS NULL OR last_error_code NOT IN ('copy_changed','copy_not_regular','active_attachment','capture_unconfirmed'));
        CREATE INDEX IF NOT EXISTS managed_attachment_retirements_owner_idx
            ON managed_attachment_retirements(owner_user_id,conversation_id,attachment_id);
        CREATE INDEX IF NOT EXISTS managed_attachment_retirements_owner_completed_idx
            ON managed_attachment_retirements(owner_user_id,completed_at,attachment_id) WHERE completed_at IS NOT NULL;
        CREATE OR REPLACE FUNCTION harness_preserve_attachment_retirement_identity()
        RETURNS trigger LANGUAGE plpgsql AS $retirement$
        BEGIN
            IF ROW(NEW.attachment_id,NEW.owner_user_id,NEW.agent_id,NEW.conversation_id,NEW.workspace_relative_path,
                NEW.original_file_name,NEW.managed_area,NEW.byte_length,NEW.sha256,NEW.source_tool_execution_id,
                NEW.source_channel_event_id,NEW.native_source_attachment_id,NEW.channel_source_mutation_revision,NEW.reason,NEW.created_at)
                IS DISTINCT FROM ROW(OLD.attachment_id,OLD.owner_user_id,OLD.agent_id,OLD.conversation_id,OLD.workspace_relative_path,
                OLD.original_file_name,OLD.managed_area,OLD.byte_length,OLD.sha256,OLD.source_tool_execution_id,
                OLD.source_channel_event_id,OLD.native_source_attachment_id,OLD.channel_source_mutation_revision,OLD.reason,OLD.created_at)
                -- An intent never changes to another; its owner only releases one whose move provably never
                -- happened, before any capture (ManagedAttachmentRetirements.Capture).
                OR (OLD.capture_attempt_id IS NOT NULL AND ROW(NEW.capture_attempt_id,NEW.capture_started_at)
                    IS DISTINCT FROM ROW(OLD.capture_attempt_id,OLD.capture_started_at)
                    AND NOT (NEW.capture_attempt_id IS NULL AND NEW.capture_started_at IS NULL AND OLD.captured_at IS NULL))
                OR (OLD.captured_at IS NOT NULL AND NEW.captured_at IS DISTINCT FROM OLD.captured_at)
                OR (OLD.completed_at IS NOT NULL AND NEW.completed_at IS DISTINCT FROM OLD.completed_at) THEN
                RAISE EXCEPTION 'attachment retirement identity/lifecycle receipt is immutable' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $retirement$;
        DROP TRIGGER IF EXISTS managed_attachment_retirement_identity ON managed_attachment_retirements;
        CREATE TRIGGER managed_attachment_retirement_identity BEFORE UPDATE ON managed_attachment_retirements
            FOR EACH ROW EXECUTE FUNCTION harness_preserve_attachment_retirement_identity();
        CREATE OR REPLACE FUNCTION harness_reject_retired_attachment_identity()
        RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $retirement$
        BEGIN
            -- AFTER the PK/FK waits, a volatile trigger takes a fresh READ
            -- COMMITTED observation. A BEFORE check could precede an uncommitted
            -- creator/deleter and then admit resurrection after waiting on the PK.
            -- Attachment ids are global, so this reads past the writer's row-level
            -- security: another owner's pending journal row also reserves the id.
            IF EXISTS(SELECT 1 FROM managed_attachment_retirements WHERE attachment_id=NEW.id) THEN
                RAISE EXCEPTION 'attachment identity has pending physical retirement' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $retirement$;
        DROP TRIGGER IF EXISTS message_attachments_retired_identity ON message_attachments;
        CREATE TRIGGER message_attachments_retired_identity AFTER INSERT OR UPDATE OF id ON message_attachments
            FOR EACH ROW EXECUTE FUNCTION harness_reject_retired_attachment_identity();
        """;

    // The copy's path must be its area's managed form for the conversation's
    // current root (agent workspace or worktree). Otherwise the root changed
    // under the copy, and absence at the new root proves nothing; capture then
    // waits (a captured copy needs only its private quarantine).
    private static async Task<CopyRoot> ResolveCopyRootAsync(ExecutionRootResolver roots,
        ManagedAttachmentRetirement copy, CancellationToken token)
    {
        ExecutionRoot root;
        // An offline remote project share is an unavailable root like any other: the copy
        // keeps its journal entry and bounded retry instead of the failure escaping untyped.
        // A captured copy also waits unless it is in the managed root's quarantine, since
        // the share's own quarantine cannot be read (RetirementQuarantines).
        try { root = await roots.ResolveAsync(copy.OwnerUserId, copy.AgentId, copy.ConversationId, token); }
        catch (ProjectStorageOfflineException) { return new(null, null, ShareOffline: true); }
        foreach (var area in new[] { "inbox", "outbox" })
            if (copy.WorkspacePath == $"{root.ManagedAreaDirectory(area)}/{copy.Id:D}/{copy.FileName}")
                return new(root.ServerPath, root.ProjectId, ShareOffline: false);
        // A chat that moved into a project since (ProjectFromConversation) left this copy in the agent workspace, whose
        // form of the path no worktree uses.
        if (root.Kind == ExecutionRootKind.Worktree && new[] { "inbox", "outbox" }
                .Any(area => copy.WorkspacePath == $"{area}/{copy.Id:D}/{copy.FileName}"))
            return new(roots.Agent(copy.OwnerUserId, copy.AgentId).ServerPath, null, ShareOffline: false);
        return default;
    }

    // Path: the copy's current root, null when unavailable or changed. Project: that root's project (a worktree).
    private readonly record struct CopyRoot(string? Path, Guid? Project, bool ShareOffline);

    // A worktree copy may have been captured to its project share's quarantine (RetirementQuarantines), which is found only
    // through the root's project: with the share offline, or the worktree gone (the root changed after capture), it cannot
    // be looked at, so absence from the managed root's quarantine proves nothing.
    private static bool ShareQuarantineUnseen(ManagedAttachmentRetirement copy, CopyRoot root) =>
        root.ShareOffline || root.Path is null && new[] { "inbox", "outbox" }
            .Any(area => copy.WorkspacePath.StartsWith(ExecutionRootLayout.ManagedAreaDirectory(true, area) + "/", StringComparison.Ordinal));

    internal static bool IsManaged(ManagedAttachmentRetirement copy) =>
        copy.Id != Guid.Empty && copy.OwnerUserId != Guid.Empty && copy.AgentId != Guid.Empty
        && copy.ConversationId != Guid.Empty && copy.ByteLength is >= 0 and <= AttachmentLimits.MediaCeilingBytes
        && copy.Sha256.Length == 32 && AttachmentEndpoints.TryFileName(copy.FileName, out var name)
        && (copy.ChannelSourceMutationRevision is null || copy.ChannelSourceMutationRevision >= 0 && copy.ChannelEventId is not null)
        && name == copy.FileName && new[] { "inbox", "outbox", ".harness/inbox", ".harness/outbox" }
            .Any(area => copy.WorkspacePath == $"{area}/{copy.Id:D}/{name}");

    /// <summary>True when the row names a file of its own. A branch's row (ConversationBranchCopy) names its original's.</summary>
    internal static bool HasOwnFile(ManagedAttachmentRetirement copy) =>
        copy.WorkspacePath.Contains($"/{copy.Id:D}/", StringComparison.Ordinal);
    internal static string OwnFileSql(string alias) => $"strpos({alias}.workspace_relative_path, '/'||{alias}.id::text||'/')>0";

    internal static async Task<bool> LockOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    // Caller owns owner→conversation/source→attachment locks. Copy only current
    // staged metadata, atomically with its deletion; no IO occurs before COMMIT.
    internal static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ManagedAttachmentRetirement copy, string reason, CancellationToken token)
    {
        if (!IsManaged(copy)) throw new IOException("Staged attachment path is not an exact managed copy.");
        if (reason == "channel_discarded" && copy.ChannelSourceMutationRevision is null
            || reason != "channel_discarded" && copy.ChannelSourceMutationRevision is not null)
            throw new ArgumentException("New channel cleanup retirement requires its exact locked source generation; independent retirement cannot claim one.");
        await using var command = new NpgsqlCommand("""
            WITH retired AS (
                DELETE FROM message_attachments WHERE id=@id AND owner_user_id=@owner
                    AND agent_id=@agent AND conversation_id=@conversation AND message_id IS NULL
                    AND workspace_relative_path=@path AND original_file_name=@name AND byte_length=@length AND sha256=@hash
                    AND source_tool_execution_id IS NOT DISTINCT FROM @tool
                    AND source_channel_event_id IS NOT DISTINCT FROM @event
                    AND native_source_attachment_id IS NOT DISTINCT FROM @native
                RETURNING *)
            INSERT INTO managed_attachment_retirements(attachment_id,owner_user_id,agent_id,conversation_id,
                workspace_relative_path,original_file_name,managed_area,byte_length,sha256,
                source_tool_execution_id,source_channel_event_id,native_source_attachment_id,channel_source_mutation_revision,reason)
            SELECT id,owner_user_id,agent_id,conversation_id,workspace_relative_path,original_file_name,
                split_part(workspace_relative_path,'/',CASE WHEN workspace_relative_path LIKE '.harness/%' THEN 2 ELSE 1 END),byte_length,sha256,
                source_tool_execution_id,source_channel_event_id,native_source_attachment_id,@source_revision,@reason FROM retired;
            """, connection, transaction);
        AddIdentity(command, copy);
        command.Parameters.AddWithValue("reason", reason);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("Staged attachment authority changed before retirement.");
    }

    internal static Task CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string connectionString, IReadOnlyList<ManagedAttachmentRetirement> copies, CancellationToken token) =>
        CommitAsync(connection, transaction, connectionString, copies, token, transaction.CommitAsync);

    internal static async Task CommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string connectionString, IReadOnlyList<ManagedAttachmentRetirement> copies, CancellationToken token,
        Func<CancellationToken, Task> commit)
    {
        try { await commit(token); }
        catch (Exception primary)
        {
            var failures = new List<Exception> { primary };
            try { await transaction.DisposeAsync(); } catch (Exception failure) { failures.Add(failure); }
            try { await connection.DisposeAsync(); } catch (Exception failure) { failures.Add(failure); }
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                // One registration holds one owner's transaction, so its copies share that owner.
                var owner = copies.Select(copy => copy.OwnerUserId).Distinct().Single();
                await using var recoveryOwnerDb = await OwnerDb.BeginAsync(connectionString, owner, deadline.Token);
                var recovery = recoveryOwnerDb.Connection;
                var recoveryTransaction = recoveryOwnerDb.Transaction;
                // Same owner fence as registration. Missing owner is meaningful:
                // deletion cannot complete until the original lock is released.
                await LockOwnerAsync(recovery, recoveryTransaction, owner, deadline.Token);
                var confirmed = true;
                var rolledBack = true;
                foreach (var copy in copies)
                {
                    await using var proof = new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM managed_attachment_retirements
                            WHERE attachment_id=@id AND owner_user_id=@owner AND agent_id=@agent AND conversation_id=@conversation
                                AND workspace_relative_path=@path AND original_file_name=@name AND byte_length=@length AND sha256=@hash
                                AND source_tool_execution_id IS NOT DISTINCT FROM @tool
                                AND source_channel_event_id IS NOT DISTINCT FROM @event
                                AND native_source_attachment_id IS NOT DISTINCT FROM @native
                                AND channel_source_mutation_revision IS NOT DISTINCT FROM @source_revision),
                            EXISTS(SELECT 1 FROM message_attachments WHERE id=@id);
                        """, recovery, recoveryTransaction);
                    AddIdentity(proof, copy);
                    await using var reader = await proof.ExecuteReaderAsync(deadline.Token);
                    await reader.ReadAsync(deadline.Token);
                    var journal = reader.GetBoolean(0); var active = reader.GetBoolean(1);
                    confirmed &= journal && !active;
                    rolledBack &= !journal && active;
                }
                if (confirmed && failures.Count == 1) return;
                if (rolledBack && failures.Count == 1)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
                throw new AttachmentRetirementUnconfirmedException(copies,
                    failures.Count == 1 ? primary : new AggregateException(failures), confirmed);
            }
            catch (AttachmentRetirementUnconfirmedException) { throw; }
            catch (Exception recoveryFailure) when (!ReferenceEquals(recoveryFailure, primary))
            {
                failures.Add(recoveryFailure);
                throw new AttachmentRetirementUnconfirmedException(copies, new AggregateException(failures));
            }
            throw;
        }
    }

    internal static async Task<ManagedAttachmentRetirement?> ReadOwnedAsync(string connectionString,
        Guid owner, Guid conversation, Guid id, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        // The web's staged-file deletion reconciles only what it staged.
        await using var command = new NpgsqlCommand($"SELECT {ReceiptColumns} FROM managed_attachment_retirements WHERE attachment_id=@id AND owner_user_id=@owner AND conversation_id=@conversation AND {AttachmentProvenance.WebStaged}", connection);
        command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ManagedAttachmentRetirement.ReadReceipt(reader) : null;
    }

    // Each operation owns one journal lock and hashes at most one copy (up to the 256 MiB media ceiling). Eight
    // automatic attempts/backoff; deterministic altered copies stay blocked.
    // Explicit same-ID DELETE may inspect/reconcile again without resetting or
    // bypassing the hash/regular-file proof, even after automatic exhaustion.
    internal static async Task<bool> CleanupAsync(string connectionString, ExecutionRootResolver roots,
        ManagedAttachmentRetirement expected, bool explicitReconciliation, CancellationToken token,
        bool confirmMissingCopies = false)
    {
        try
        {
            return await CleanupCoreAsync(connectionString, roots, expected, explicitReconciliation, token,
            confirmMissingCopies: confirmMissingCopies);
        }
        catch (AttachmentRetirementCleanupException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException
            or NpgsqlException or TimeoutException or OperationCanceledException)
        { throw new AttachmentRetirementCleanupException(expected, "cleanup_unavailable", failure); }
    }

    // Five seconds for the journal and the renames, and time to read the copy at 8 MiB/s, which a share on a 100 Mbit/s
    // link still reaches: a fixed bound would never let a large copy there be proved and deleted.
    internal static TimeSpan CleanupDeadline(long byteLength) => TimeSpan.FromSeconds(5 + byteLength / (8 * 1024 * 1024));

    private static async Task<bool> CleanupCoreAsync(string connectionString, ExecutionRootResolver roots,
        ManagedAttachmentRetirement expected, bool explicitReconciliation, CancellationToken token,
        bool attemptCharged = false, Guid? captureOwner = null, bool confirmMissingCopies = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CleanupDeadline(expected.ByteLength));
        var bounded = deadline.Token;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, expected.OwnerUserId, bounded);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        ManagedAttachmentRetirement copy; int attempts; string? previousError; bool available; bool completed; bool captured; Guid? captureAttempt;
        await using (var command = new NpgsqlCommand($"SELECT {ReceiptColumns},automatic_attempts,last_error_code,available_at<=clock_timestamp(),completed_at IS NOT NULL,captured_at IS NOT NULL,capture_attempt_id FROM managed_attachment_retirements WHERE attachment_id=@id AND owner_user_id=@owner FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("id", expected.Id);
            command.Parameters.AddWithValue("owner", expected.OwnerUserId);
            await using var reader = await command.ExecuteReaderAsync(bounded);
            if (!await reader.ReadAsync(bounded)) return true; // A joined earlier cleanup already settled.
            copy = ManagedAttachmentRetirement.ReadReceipt(reader); attempts = reader.GetInt32(ReceiptColumnCount);
            previousError = reader.IsDBNull(ReceiptColumnCount + 1) ? null : reader.GetString(ReceiptColumnCount + 1);
            available = reader.GetBoolean(ReceiptColumnCount + 2); completed = reader.GetBoolean(ReceiptColumnCount + 3);
            captured = reader.GetBoolean(ReceiptColumnCount + 4);
            captureAttempt = reader.IsDBNull(ReceiptColumnCount + 5) ? null : reader.GetGuid(ReceiptColumnCount + 5);
        }
        if (!SameIdentity(copy, expected) || !IsManaged(copy))
            throw new InvalidOperationException("Attachment retirement identity changed before cleanup.");
        if (completed) return true; // Never recapture a recreated original name.
        if (attempts is < 0 or > MaxAutomaticAttempts)
            throw new InvalidOperationException("Attachment retirement attempt count is invalid.");
        if (!explicitReconciliation && !attemptCharged && (!available || attempts >= MaxAutomaticAttempts
            || previousError is "copy_changed" or "copy_not_regular" or "active_attachment" or "capture_unconfirmed"))
            return false;
        if (!explicitReconciliation && !attemptCharged)
        {
            // Charge admission before fallible IO. A crash/timeout cannot turn
            // the same physical work into unbounded uncharged automatic retries.
            await using var admission = new NpgsqlCommand("""
                UPDATE managed_attachment_retirements SET automatic_attempts=automatic_attempts+1,
                    available_at=clock_timestamp()+make_interval(secs=>LEAST(300,5*(1<<(automatic_attempts+1))))
                    WHERE attachment_id=@id;
                """, connection, transaction);
            admission.Parameters.AddWithValue("id", copy.Id);
            await admission.ExecuteNonQueryAsync(bounded);
            await transaction.CommitAsync(bounded);
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            return await CleanupCoreAsync(connectionString, roots, expected, false, bounded,
                attemptCharged: true, captureOwner: captureOwner, confirmMissingCopies: confirmMissingCopies);
        }
        string? error = null;
        await using (var active = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM message_attachments WHERE id=@id)", connection, transaction))
        {
            active.Parameters.AddWithValue("id", copy.Id);
            if ((bool)(await active.ExecuteScalarAsync(bounded))!) error = "active_attachment";
        }
        // Resolve the copy's root before any capture intent, so an unavailable
        // or changed root never leaves an unowned intent behind.
        var workspaces = roots.Workspaces;
        var root = default(CopyRoot);
        if (error is null)
        {
            root = await ResolveCopyRootAsync(roots, copy, bounded);
            if (root.Path is null && !captured) error = "workspace_unavailable";
        }
        string? quarantinePath = null;
        var releaseCapture = false;
        if (error is null && captureAttempt is null)
        {
            // Likewise open the original's directory and a quarantine on its mount before
            // the intent, so a definite failure here (no quarantine, another mount) leaves
            // none behind for a later attempt.
            try
            {
                using var quarantines = RetirementQuarantines.Open(workspaces, copy, root.Project);
                quarantinePath = quarantines.Path;
                using var source = WorkspaceFileSystem.OpenParentIfExists(root.Path!, copy.WorkspacePath);
                if (source is not null) _ = quarantines.CaptureTarget(source);
            }
            catch (UnauthorizedAccessException) { error = "workspace_unavailable"; }
            catch (IOException) { error = "cleanup_unavailable"; }
        }
        if (error is null)
        {
            if (captureAttempt is null)
            {
                // Only the owner of this CONFIRMED durable nonce may touch the
                // public name once. Unknown COMMIT never grants that authority.
                var nonce = Guid.NewGuid();
                await using var intent = new NpgsqlCommand("UPDATE managed_attachment_retirements SET capture_attempt_id=@nonce,capture_started_at=clock_timestamp() WHERE attachment_id=@id", connection, transaction);
                intent.Parameters.AddWithValue("nonce", nonce); intent.Parameters.AddWithValue("id", copy.Id);
                await intent.ExecuteNonQueryAsync(bounded);
                await transaction.CommitAsync(bounded);
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                return await CleanupCoreAsync(connectionString, roots, expected, explicitReconciliation,
                    bounded, attemptCharged, nonce, confirmMissingCopies);
            }
            if (explicitReconciliation && confirmMissingCopies)
            {
                // A separate acknowledgement, never capture or deletion. The
                // durable intent above survives an unknown final COMMIT so a
                // later name cannot be adopted by automatic recovery.
                using var quarantines = RetirementQuarantines.Open(workspaces, copy, root.Project);
                // An offline share is unknown IO: neither its original nor its quarantine can be observed absent (docs/media.md).
                if (root.ShareOffline)
                    throw new AttachmentRetirementCleanupException(copy, "workspace_unavailable", quarantinePath: quarantines.Path);
                using var source = root.Path is null ? null
                    : WorkspaceFileSystem.OpenParentIfExists(root.Path, copy.WorkspacePath);
                if (quarantines.Holding() is not null || source is not null && source.EntryExists())
                    throw new AttachmentRetirementCleanupException(copy, "copies_present", quarantinePath: quarantines.Path);
                await using var confirmedMissing = new NpgsqlCommand("""
                    UPDATE managed_attachment_retirements SET captured_at=COALESCE(captured_at,clock_timestamp()),
                        completed_at=clock_timestamp(),last_error_code=NULL WHERE attachment_id=@id;
                    """, connection, transaction);
                confirmedMissing.Parameters.AddWithValue("id", copy.Id);
                await confirmedMissing.ExecuteNonQueryAsync(bounded);
                await transaction.CommitAsync(bounded);
                return true;
            }
            var needsCaptureProof = false;
            try
            {
                using var quarantines = RetirementQuarantines.Open(workspaces, copy, root.Project);
                quarantinePath = quarantines.Path;
                var held = quarantines.Holding();
                if (held is null && !captured)
                {
                    if (captureAttempt != captureOwner)
                    {
                        error = "capture_unconfirmed";
                    }
                    else if (Capture(quarantines, root.Path!, copy.WorkspacePath) is { } unmoved)
                    {
                        // The original provably never moved: release this intent, so a later attempt can capture.
                        releaseCapture = true;
                        error = unmoved;
                    }
                    else needsCaptureProof = true; // Includes the one owned absence observation.
                    held = releaseCapture ? null : quarantines.Holding();
                }
                if (held is { } destination)
                {
                    quarantinePath = destination.Path;
                    if (!captured) needsCaptureProof = true;
                    else
                    {
                        await using var stream = destination.Directory.OpenFileForRead();
                        if (!await MatchesSavedBytesAsync(stream, copy.ByteLength, copy.Sha256, bounded)) error = "copy_changed";
                        else destination.Directory.TryDeleteFile(copy.FileName);
                    }
                }
                // Absent from the managed root's quarantine proves nothing while a share quarantine may hold it unseen.
                else if (captured && ShareQuarantineUnseen(copy, root)) error = "workspace_unavailable";
                if (!needsCaptureProof && error is null)
                {
                    if (!quarantines.TryRemove())
                        error = "cleanup_unavailable";
                    else if (root.Path is not null)
                        WorkspaceFileSystem.PruneEmptyFileParent(copy.WorkspacePath, root.Path);
                }
            }
            catch (UnauthorizedAccessException) { error = "workspace_unavailable"; }
            catch (IOException) { error = "cleanup_unavailable"; }
            if (needsCaptureProof)
            {
                await using var capture = new NpgsqlCommand("UPDATE managed_attachment_retirements SET captured_at=clock_timestamp() WHERE attachment_id=@id", connection, transaction);
                capture.Parameters.AddWithValue("id", copy.Id);
                await capture.ExecuteNonQueryAsync(bounded);
                // Durably transfer ownership BEFORE any unlink. A timeout or
                // lost final acknowledgement cannot forget capture and adopt a
                // replacement. The next phase reacquires the same journal lock.
                await transaction.CommitAsync(bounded);
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                return await CleanupCoreAsync(connectionString, roots, expected,
                    explicitReconciliation, bounded, attemptCharged, captureOwner: null, confirmMissingCopies: confirmMissingCopies);
            }
        }
        if (error is null)
        {
            await using var settled = new NpgsqlCommand("UPDATE managed_attachment_retirements SET completed_at=clock_timestamp(),last_error_code=NULL WHERE attachment_id=@id", connection, transaction);
            settled.Parameters.AddWithValue("id", copy.Id);
            await settled.ExecuteNonQueryAsync(bounded);
            await transaction.CommitAsync(bounded);
            return true;
        }
        await using (var failed = new NpgsqlCommand("""
            UPDATE managed_attachment_retirements SET automatic_attempts=@attempts,last_error_code=@error,
                available_at=clock_timestamp()+make_interval(secs=>LEAST(300,5*(1<<@attempts))) WHERE attachment_id=@id;
            """, connection, transaction))
        {
            failed.Parameters.AddWithValue("id", copy.Id);
            failed.Parameters.AddWithValue("attempts", attempts);
            failed.Parameters.AddWithValue("error", error);
            await failed.ExecuteNonQueryAsync(bounded);
        }
        if (releaseCapture)
        {
            // Still under the row lock that made this pass the intent's owner; the identity trigger admits exactly
            // this release of an uncaptured intent. A lost COMMIT keeps the intent: capture_unconfirmed, as before.
            await using var release = new NpgsqlCommand(
                "UPDATE managed_attachment_retirements SET capture_attempt_id=NULL,capture_started_at=NULL WHERE attachment_id=@id AND capture_attempt_id=@nonce AND captured_at IS NULL",
                connection, transaction);
            release.Parameters.AddWithValue("id", copy.Id);
            release.Parameters.AddWithValue("nonce", captureOwner!.Value);
            if (await release.ExecuteNonQueryAsync(bounded) != 1)
                throw new InvalidOperationException("Attachment retirement capture intent changed under its row lock.");
        }
        await transaction.CommitAsync(bounded);
        throw new AttachmentRetirementCleanupException(copy, error, quarantinePath: quarantinePath);
    }

    // The capture intent owner's one action on the original name: its move into the quarantine, or the observation that it
    // is absent (native ENOENT alone proves absence; permission, links, directories or arbitrary IO failures never do). Null
    // then, and the capture proof is recorded next. An error code instead when the original provably never moved, so the
    // intent may be released for a later attempt: no rename was issued, or the rename failed definitely
    // (WorkspaceFileSystem.IsDefiniteRenameFailure) and, after asking a share's server for fresh attributes, the quarantine
    // holds nothing and the original's path still names the entry it named just before, unchanged (EntryIdentity: an
    // agent's replacement is another inode). Both are needed, because neither sees a move on every share, as
    // measured: an NFSv4.2 client may keep answering the quarantine lookup from its own
    // cache, but reports the moved inode's new change time; an SMB client asks the server for both names, but Samba reports
    // the modification time as the change time, which a rename leaves alone. Anything else throws and the intent stays:
    // capture_unconfirmed until an operator reconciles, because the move may have happened.
    private static string? Capture(RetirementQuarantines quarantines, string root, string relativePath)
    {
        WorkspaceFileSystem.DirectoryHandle? source;
        WorkspaceFileSystem.DirectoryHandle target;
        WorkspaceFileSystem.EntryIdentity? before;
        try
        {
            source = WorkspaceFileSystem.OpenParentIfExists(root, relativePath);
            if (source is null) return null;
        }
        catch (UnauthorizedAccessException) { return "workspace_unavailable"; }
        catch (IOException) { return "cleanup_unavailable"; }
        using (source)
        {
            try
            {
                target = quarantines.CaptureTarget(source);
                before = source.Identity();
            }
            catch (UnauthorizedAccessException) { return "workspace_unavailable"; }
            catch (IOException) { return "cleanup_unavailable"; }
            try
            {
                _ = source.TryMoveTo(target);
                return null;
            }
            catch (IOException failure) when (before is not null && WorkspaceFileSystem.IsDefiniteRenameFailure(failure))
            {
                quarantines.Revalidate();
                using var current = WorkspaceFileSystem.OpenParentIfExists(root, relativePath);
                current?.Revalidate();
                if (quarantines.Holding() is null && current?.Identity() == before) return "cleanup_unavailable";
                throw;
            }
        }
    }

    // Caller retains/disposes the stream. Observe at most expected bytes plus
    // one overflow witness; a length check alone cannot bound a growing inode.
    // This is byte validation, not immutability against independent open writers.
    internal static async Task<bool> MatchesSavedBytesAsync(Stream stream, long expectedLength,
        byte[] expectedHash, CancellationToken token)
    {
        if (expectedLength is < 0 or > AttachmentLimits.MediaCeilingBytes || expectedHash.Length != 32)
            throw new ArgumentException("Attachment retirement byte proof is invalid.");
        token.ThrowIfCancellationRequested();
        if (stream.CanSeek && stream.Length != expectedLength) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[16 * 1024];
        var remaining = expectedLength;
        while (remaining > 0)
        {
            var requested = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, requested), token);
            if (read < 0 || read > requested) throw new IOException("Attachment stream violated its read-count contract.");
            if (read == 0) return false;
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        var extra = await stream.ReadAsync(buffer.AsMemory(0, 1), token);
        if (extra is < 0 or > 1) throw new IOException("Attachment stream violated its read-count contract.");
        return extra == 0 && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedHash);
    }

    private static bool SameIdentity(ManagedAttachmentRetirement left, ManagedAttachmentRetirement right) =>
        left.Id == right.Id && left.OwnerUserId == right.OwnerUserId && left.AgentId == right.AgentId
        && left.ConversationId == right.ConversationId && left.WorkspacePath == right.WorkspacePath
        && left.FileName == right.FileName && left.ByteLength == right.ByteLength
        && left.Sha256.AsSpan().SequenceEqual(right.Sha256) && left.ToolExecutionId == right.ToolExecutionId
        && left.ChannelEventId == right.ChannelEventId && left.NativeAttachmentId == right.NativeAttachmentId
        && left.ChannelSourceMutationRevision == right.ChannelSourceMutationRevision;

    private static void AddIdentity(NpgsqlCommand command, ManagedAttachmentRetirement copy)
    {
        command.Parameters.AddWithValue("id", copy.Id); command.Parameters.AddWithValue("owner", copy.OwnerUserId);
        command.Parameters.AddWithValue("agent", copy.AgentId); command.Parameters.AddWithValue("conversation", copy.ConversationId);
        command.Parameters.AddWithValue("path", copy.WorkspacePath); command.Parameters.AddWithValue("name", copy.FileName);
        command.Parameters.AddWithValue("length", copy.ByteLength); command.Parameters.AddWithValue("hash", copy.Sha256);
        command.Parameters.Add("tool", NpgsqlDbType.Uuid).Value = (object?)copy.ToolExecutionId ?? DBNull.Value;
        command.Parameters.Add("event", NpgsqlDbType.Uuid).Value = (object?)copy.ChannelEventId ?? DBNull.Value;
        command.Parameters.Add("native", NpgsqlDbType.Text).Value = (object?)copy.NativeAttachmentId ?? DBNull.Value;
        command.Parameters.Add("source_revision", NpgsqlDbType.Bigint).Value = (object?)copy.ChannelSourceMutationRevision ?? DBNull.Value;
    }
}
