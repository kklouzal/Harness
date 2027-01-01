using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Durable state of coding projects (PHASE2-DESIGN D2). A project owns one bare repository;
/// <c>project_branches</c> is the durable record of a conversation's branch and worktree and
/// outlives the conversation (agent deletion cascades conversations away, while the worktree,
/// branch and checkpoints stay until the maintenance worker retires them).
/// <c>coding_conversations</c> holds the live per-conversation state (mode, sync) and cascades with
/// its conversation. Checkpoints, rewinds and diagnostics hang off the branch record.
/// </summary>
internal static partial class CodingSchema
{
    internal const int MaximumProjectNameLength = 100;
    internal const int MaximumDiagnosticMessageLength = 1000;
    internal const int MaximumCheckpointLabelLength = 200;
    internal const int MaximumFrameContentBytes = 8192;
    internal const string ShaPattern = "^[0-9a-f]{40}$";

    internal static readonly string SchemaSql = $$"""
        CREATE TABLE IF NOT EXISTS projects (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name = btrim(name) AND char_length(name) BETWEEN 1 AND {{MaximumProjectNameLength}}),
            default_branch text NOT NULL CHECK (default_branch ~ '^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$'
                AND default_branch NOT LIKE '%.lock' AND strpos(default_branch, '..') = 0),
            default_agent_id uuid,
            default_provider_id uuid,
            default_model text CHECK (default_model IS NULL OR (default_model = btrim(default_model)
                AND char_length(default_model) BETWEEN 1 AND 500)),
            storage_kind text NOT NULL DEFAULT 'local' CHECK (storage_kind IN ('local', 'nfs', 'smb')),
            state text NOT NULL CHECK (state IN ('creating', 'ready')),
            main_commit text CHECK (main_commit IS NULL OR main_commit ~ '{{ShaPattern}}'),
            soft_quota_bytes bigint NOT NULL DEFAULT 10737418240 CHECK (soft_quota_bytes > 0),
            snapshots_since_pack integer NOT NULL DEFAULT 0 CHECK (snapshots_since_pack >= 0),
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (id, owner_user_id),
            FOREIGN KEY (default_agent_id, owner_user_id) REFERENCES agents(id, owner_user_id)
                ON DELETE SET NULL (default_agent_id),
            CONSTRAINT projects_default_provider_fkey FOREIGN KEY (default_provider_id) REFERENCES providers(id)
                ON DELETE SET NULL,
            CHECK (default_model IS NULL OR default_provider_id IS NOT NULL),
            CHECK ((state = 'ready') = (main_commit IS NOT NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS projects_owner_name_idx ON projects(owner_user_id, lower(name));
        -- Remote storage (docs/remote-storage.md): non-secret share settings and the git
        -- compatibility report probed at creation; the SMB password lives in the server-only
        -- credential store, never here. A project's storage kind never changes after creation.
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS storage_settings jsonb
            CHECK (storage_settings IS NULL OR jsonb_typeof(storage_settings) = 'object');
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS storage_compatibility jsonb
            CHECK (storage_compatibility IS NULL OR jsonb_typeof(storage_compatibility) = 'object');
        DO $project_storage_kind$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'projects'::regclass
                AND conname = 'projects_storage_settings_kind_check') THEN
                ALTER TABLE projects ADD CONSTRAINT projects_storage_settings_kind_check
                    CHECK ((storage_kind = 'local') = (storage_settings IS NULL));
            END IF;
        END $project_storage_kind$;

        CREATE TABLE IF NOT EXISTS project_branches (
            conversation_id uuid PRIMARY KEY,
            project_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            branch_name text NOT NULL CHECK (branch_name ~ '^harness/[a-z0-9][a-z0-9-]{0,62}$'),
            base_commit text NOT NULL CHECK (base_commit ~ '{{ShaPattern}}'),
            forked_from_checkpoint_id uuid,
            status text NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'abandoned', 'merged')),
            worktree_state text NOT NULL CHECK (worktree_state IN ('pending', 'present', 'removing', 'reclaiming', 'removed')),
            worktree_error text CHECK (worktree_error IS NULL OR char_length(worktree_error) <= {{MaximumDiagnosticMessageLength}}),
            status_changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            last_activity_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            dependencies_reclaimed_at timestamptz,
            retired_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (project_id, owner_user_id) REFERENCES projects(id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (project_id, branch_name),
            UNIQUE (conversation_id, owner_user_id)
        );
        CREATE INDEX IF NOT EXISTS project_branches_project_idx ON project_branches(project_id, created_at);
        -- Upstream integration: a merged pull request settles the branch (merge_commit), and
        -- notified_tip is the last branch tip handed to the upstream push queue.
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS merge_commit text
            CHECK (merge_commit IS NULL OR merge_commit ~ '{{ShaPattern}}');
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS notified_tip text
            CHECK (notified_tip IS NULL OR notified_tip ~ '{{ShaPattern}}');

        CREATE TABLE IF NOT EXISTS coding_conversations (
            conversation_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            project_id uuid NOT NULL,
            mode text NOT NULL DEFAULT 'build' CHECK (mode IN ('build', 'plan')),
            mode_revision bigint NOT NULL DEFAULT 1 CHECK (mode_revision > 0),
            mode_changed_at timestamptz,
            sync_operation text CHECK (sync_operation IS NULL OR sync_operation IN ('rebase', 'merge')),
            sync_started_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES project_branches(conversation_id, owner_user_id) ON DELETE CASCADE,
            CHECK ((sync_operation IS NULL) = (sync_started_at IS NULL))
        );

        -- Set when the first turn of a forked conversation delivered where the fork started (CodingOverlay).
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS fork_noted_at timestamptz;
        -- Git and storage work never runs inside a transaction. Under the row lock the work is claimed by
        -- one of these durable marks; the work runs with no lock held and the mark's owner settles it:
        -- a conversation's rewind or redo, a worktree being removed or cleaned (worktree_state), a
        -- default-branch rename, a remote project being deleted. Startup settles what a crash left.
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS git_operation_id uuid;
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS renaming_default_branch text;
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS deletion_claimed_at timestamptz;

        CREATE TABLE IF NOT EXISTS coding_checkpoints (
            id uuid PRIMARY KEY,
            conversation_id uuid NOT NULL REFERENCES project_branches(conversation_id) ON DELETE CASCADE,
            sequence integer NOT NULL CHECK (sequence > 0),
            kind text NOT NULL CHECK (kind IN ('base', 'snapshot', 'turn', 'milestone', 'sync')),
            run_id uuid,
            run_sequence integer CHECK (run_sequence IS NULL OR run_sequence >= 0),
            ref_name text CHECK (ref_name IS NULL OR ref_name ~ '^refs/harness/[A-Za-z0-9/-]{1,200}$'),
            commit_sha text NOT NULL CHECK (commit_sha ~ '{{ShaPattern}}'),
            tree_sha text NOT NULL CHECK (tree_sha ~ '{{ShaPattern}}'),
            label text CHECK (label IS NULL OR char_length(label) BETWEEN 1 AND {{MaximumCheckpointLabelLength}}),
            files_changed integer NOT NULL DEFAULT 0 CHECK (files_changed >= 0),
            insertions integer NOT NULL DEFAULT 0 CHECK (insertions >= 0),
            deletions integer NOT NULL DEFAULT 0 CHECK (deletions >= 0),
            omitted_files jsonb NOT NULL DEFAULT '[]'::jsonb CHECK (jsonb_typeof(omitted_files) = 'array'),
            ref_deleted_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (conversation_id, sequence),
            -- The branch start has no run; a step and a turn commit have one; a sync or milestone has the run whose
            -- tool made it, or none when the user made it (schema 20, RunlessCheckpointsSql). The second check keeps
            -- the name PostgreSQL gave it while the unnamed run check of schemas up to 19 stood before it.
            CONSTRAINT coding_checkpoints_run_check
                CHECK ((kind <> 'base' OR run_id IS NULL) AND (kind NOT IN ('snapshot', 'turn') OR run_id IS NOT NULL)),
            CONSTRAINT coding_checkpoints_check1 CHECK (kind <> 'snapshot' OR ref_name IS NOT NULL)
        );
        CREATE INDEX IF NOT EXISTS coding_checkpoints_run_idx ON coding_checkpoints(run_id) WHERE run_id IS NOT NULL;

        CREATE TABLE IF NOT EXISTS coding_rewinds (
            id uuid PRIMARY KEY,
            conversation_id uuid NOT NULL REFERENCES project_branches(conversation_id) ON DELETE CASCADE,
            checkpoint_id uuid NOT NULL REFERENCES coding_checkpoints(id) ON DELETE CASCADE,
            scope text NOT NULL CHECK (scope IN ('files', 'files_and_conversation')),
            origin text NOT NULL CHECK (origin IN ('user', 'agent')),
            target_run_id uuid,
            visible_through_run_sequence integer,
            safety_ref text NOT NULL CHECK (safety_ref ~ '^refs/harness/safety/[A-Za-z0-9/-]{1,200}$'),
            safety_commit text NOT NULL CHECK (safety_commit ~ '{{ShaPattern}}'),
            previous_tip text NOT NULL CHECK (previous_tip ~ '{{ShaPattern}}'),
            reset_tip text CHECK (reset_tip IS NULL OR reset_tip ~ '{{ShaPattern}}'),
            restored_paths integer NOT NULL CHECK (restored_paths >= 0),
            state text NOT NULL CHECK (state IN ('pending', 'applied', 'restored', 'redone', 'superseded')),
            applied_run_id uuid,
            noted_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            settled_at timestamptz,
            CHECK (scope = 'files' OR target_run_id IS NOT NULL),
            CHECK ((state = 'pending') = (scope = 'files_and_conversation' AND settled_at IS NULL)),
            CHECK ((state = 'applied') = (applied_run_id IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS coding_rewinds_conversation_idx ON coding_rewinds(conversation_id, created_at DESC);
        CREATE UNIQUE INDEX IF NOT EXISTS coding_rewinds_one_pending_idx ON coding_rewinds(conversation_id)
            WHERE state = 'pending';
        -- Edit and resend: the edited turn (target_run_id) is hidden too, so no prefix stays visible.
        ALTER TABLE coding_rewinds ADD COLUMN IF NOT EXISTS hides_target boolean NOT NULL DEFAULT false;
        DO $coding_rewinds_hides_target$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'coding_rewinds'::regclass
                AND conname = 'coding_rewinds_hides_target_check') THEN
                ALTER TABLE coding_rewinds ADD CONSTRAINT coding_rewinds_hides_target_check CHECK (NOT hides_target
                    OR (scope = 'files_and_conversation' AND visible_through_run_sequence IS NULL));
            END IF;
        END $coding_rewinds_hides_target$;

        CREATE TABLE IF NOT EXISTS coding_maintenance (
            project_id uuid NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            task text NOT NULL CHECK (task IN ('pack', 'retention', 'reconcile', 'reclaim', 'measure')),
            due_at timestamptz NOT NULL,
            lease_id uuid,
            lease_expires_at timestamptz,
            last_completed_at timestamptz,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= {{MaximumDiagnosticMessageLength}}),
            result jsonb,
            PRIMARY KEY (project_id, task),
            CHECK ((lease_id IS NULL) = (lease_expires_at IS NULL))
        );
        CREATE INDEX IF NOT EXISTS coding_maintenance_due_idx ON coding_maintenance(due_at);

        CREATE TABLE IF NOT EXISTS coding_diagnostics (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            project_id uuid NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            conversation_id uuid REFERENCES project_branches(conversation_id) ON DELETE CASCADE,
            run_id uuid,
            kind text NOT NULL CHECK (kind IN ('snapshot_failed', 'turn_commit_failed', 'invariant_violation',
                'worktree_unavailable', 'large_files_omitted', 'maintenance_failed', 'storage_warning')),
            code text NOT NULL CHECK (code ~ '^[a-z][a-z_]{0,63}$'),
            message text NOT NULL CHECK (char_length(message) BETWEEN 1 AND {{MaximumDiagnosticMessageLength}}),
            occurrences integer NOT NULL DEFAULT 1 CHECK (occurrences > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            last_seen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            resolved_at timestamptz
        );
        CREATE UNIQUE INDEX IF NOT EXISTS coding_diagnostics_open_idx
            ON coding_diagnostics(project_id, conversation_id, kind, code) NULLS NOT DISTINCT
            WHERE resolved_at IS NULL;

        CREATE TABLE IF NOT EXISTS coding_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            mode text NOT NULL CHECK (mode IN ('build', 'plan')),
            content text NOT NULL CHECK (octet_length(content) BETWEEN 1 AND {{MaximumFrameContentBytes}}),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (scope_id, window_key, anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS coding_frames_anchor_idx ON coding_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS coding_frames_run_idx ON coding_frames(run_id);

        DO $deny_rules_project$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'deny_rules'::regclass
                AND conname = 'deny_rules_project_fk') THEN
                DELETE FROM deny_rules r WHERE r.project_id IS NOT NULL
                    AND NOT EXISTS(SELECT 1 FROM projects p WHERE p.id = r.project_id);
                ALTER TABLE deny_rules ADD CONSTRAINT deny_rules_project_fk
                    FOREIGN KEY (project_id) REFERENCES projects(id) ON DELETE CASCADE;
            END IF;
        END $deny_rules_project$;

        -- Coding bindings target a project of their owner. NO ACTION (neither cascade nor set
        -- null): deleting a project that a binding still targets is refused (DeleteProjectRowsAsync
        -- names the bindings); deleting the owner removes both sides in one statement.
        DO $channel_bindings_project$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'channel_bindings'::regclass
                AND conname = 'channel_bindings_project_fk') THEN
                UPDATE channel_bindings b SET project_id = NULL, attach_diff = FALSE
                WHERE b.project_id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM projects p
                    WHERE p.id = b.project_id AND p.owner_user_id = b.owner_user_id);
                ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_project_fk
                    FOREIGN KEY (project_id, owner_user_id) REFERENCES projects(id, owner_user_id);
            END IF;
        END $channel_bindings_project$;

        -- The turn commit of a channel-originated coding run was attempted (committed or not); the
        -- run's final channel reply waits for this row so it can carry the turn's change summary.
        CREATE TABLE IF NOT EXISTS coding_turn_settlements (
            run_id uuid PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
            settled_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        -- Project terminals (CodingTerminalService): a row from admission until the PTY's cleanup
        -- is confirmed. Mode switches, rewinds, deletion and worktree removal read it; a server
        -- start removes the previous lifetime's rows after the runtime closed every PTY.
        CREATE TABLE IF NOT EXISTS coding_terminals (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            agent_id uuid NOT NULL,
            mode text NOT NULL CHECK (mode IN ('build', 'plan')),
            cleanup_error text CHECK (cleanup_error IS NULL OR char_length(cleanup_error) BETWEEN 1 AND {{MaximumDiagnosticMessageLength}}),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS coding_terminals_conversation_idx ON coding_terminals(conversation_id, created_at);
        """;

    /// <summary>
    /// Schema 24: <c>coding_checkpoints.noted_at</c>, when the agent was told of a checkpoint the user made outside a run
    /// (CodingOverlay.PendingUserCheckpointNotesAsync), as <c>coding_rewinds.noted_at</c> is for a files-only rewind. The
    /// user's syncs and milestones that exist when the column is added are marked noted: turns have run since, and a
    /// notice about them now would describe an old state as news. Idempotent (the mark is made only with the column).
    /// </summary>
    internal const string NotedCheckpointsSql = """
        DO $noted_checkpoints$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema()
                    AND table_name = 'coding_checkpoints' AND column_name = 'noted_at') THEN
                ALTER TABLE coding_checkpoints ADD COLUMN noted_at timestamptz;
                UPDATE coding_checkpoints SET noted_at = created_at WHERE run_id IS NULL AND kind IN ('sync', 'milestone');
            END IF;
        END $noted_checkpoints$;
        """;

    /// <summary>
    /// Schema 20: a <c>sync</c> or <c>milestone</c> checkpoint may have no run (the user's own sync and milestones).
    /// Replaces the check of schemas up to 19, <c>CHECK ((kind = 'base') = (run_id IS NULL))</c>. That check was declared
    /// without a name in the table's CREATE TABLE, so PostgreSQL named it (<c>coding_checkpoints_check</c>, or with a
    /// number appended where that name was taken in the schema); it is therefore found among the table's checks by
    /// its definition under any name, compared without whitespace, parentheses, casts and letter case, because the
    /// text <c>pg_get_constraintdef</c> prints is not a contract across PostgreSQL versions. Idempotent: a database
    /// that already has the new check and no old one (a fresh one, or a second run) is left as it is. A database
    /// with neither is not one this step understands, and the migration stops with the table's checks in the error
    /// instead of leaving it without the rule.
    /// </summary>
    internal const string RunlessCheckpointsSql = """
        DO $runless_checkpoints$ DECLARE old_check text; found_old boolean := FALSE; BEGIN
            FOR old_check IN SELECT conname FROM pg_constraint
                WHERE conrelid = 'coding_checkpoints'::regclass AND contype = 'c' AND conname <> 'coding_checkpoints_run_check'
                  AND lower(regexp_replace(pg_get_constraintdef(oid), '::[A-Za-z_"]+( varying)?|[\s()]', '', 'g'))
                      IN ('checkkind=''base''=run_idisnull', 'checkrun_idisnull=kind=''base''')
            LOOP
                EXECUTE format('ALTER TABLE coding_checkpoints DROP CONSTRAINT %I', old_check);
                found_old := TRUE;
            END LOOP;
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'coding_checkpoints'::regclass AND contype = 'c'
                AND conname = 'coding_checkpoints_run_check') THEN
                IF NOT found_old THEN
                    RAISE EXCEPTION 'Schema 20: coding_checkpoints has neither the check (kind = ''base'') = (run_id IS NULL) nor coding_checkpoints_run_check. Its checks: %',
                        (SELECT COALESCE(string_agg(conname || ' ' || pg_get_constraintdef(oid), '; ' ORDER BY conname), 'none')
                         FROM pg_constraint WHERE conrelid = 'coding_checkpoints'::regclass AND contype = 'c');
                END IF;
                ALTER TABLE coding_checkpoints ADD CONSTRAINT coding_checkpoints_run_check
                    CHECK ((kind <> 'base' OR run_id IS NULL) AND (kind NOT IN ('snapshot', 'turn') OR run_id IS NOT NULL));
            END IF;
        END $runless_checkpoints$;
        """;

    /// <summary>
    /// Foreign keys from the upstream tables (UpstreamStore) to this module's rows; runs after both
    /// schemas exist. Orphaned upstream rows (none in a consistent database) are removed first.
    /// </summary>
    internal const string UpstreamForeignKeysSql = """
        DO $upstream_keys$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'project_upstreams'::regclass
                AND conname = 'project_upstreams_project_fk') THEN
                DELETE FROM project_upstreams u WHERE NOT EXISTS(SELECT 1 FROM projects p
                    WHERE p.id = u.project_id AND p.owner_user_id = u.owner_user_id);
                ALTER TABLE project_upstreams ADD CONSTRAINT project_upstreams_project_fk
                    FOREIGN KEY (project_id, owner_user_id) REFERENCES projects(id, owner_user_id) ON DELETE CASCADE;
            END IF;
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'project_pull_requests'::regclass
                AND conname = 'project_pull_requests_branch_fk') THEN
                DELETE FROM project_pull_requests r WHERE NOT EXISTS(SELECT 1 FROM project_branches b
                    WHERE b.conversation_id = r.conversation_id AND b.owner_user_id = r.owner_user_id);
                ALTER TABLE project_pull_requests ADD CONSTRAINT project_pull_requests_branch_fk
                    FOREIGN KEY (conversation_id, owner_user_id) REFERENCES project_branches(conversation_id, owner_user_id)
                    ON DELETE CASCADE;
            END IF;
        END $upstream_keys$;
        """;

    /// <summary>What every default-branch refusal says the name must be.</summary>
    internal const string DefaultBranchRule =
        "a simple branch name (letters, digits, '.', '_' and '-', at most 63 characters) other than 'harness', which holds the conversation branches";

    // `harness` (in any case: a share may fold case) cannot exist beside the conversation branches `harness/<slug>`:
    // git stores a branch as a file, so no worktree could ever be created.
    internal static bool IsValidDefaultBranch(string? name) =>
        name is not null && DefaultBranchPattern().IsMatch(name) && !name.EndsWith(".lock", StringComparison.Ordinal)
        && !name.Contains("..", StringComparison.Ordinal) && name != "HEAD" && !name.Equals("harness", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>harness/&lt;slug&gt;-&lt;first 8 hex of the conversation id&gt;</c>: lowercase ASCII letters,
    /// digits and single hyphens from the title, so every name is a valid, unique ref name.
    /// </summary>
    internal static string BranchName(string title, Guid conversationId)
    {
        var stem = UpstreamRefNames.Slug(title, 40);
        if (stem.Length == 0) stem = "conversation";
        return $"harness/{stem}-{conversationId.ToString("N")[..8]}";
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DefaultBranchPattern();
}

internal enum CodingCheckpointKind { Base, Snapshot, Turn, Milestone, Sync }

/// <summary>A coding mode's stored and wire name (<c>build</c>/<c>plan</c>, CHECK-constrained in the schema).</summary>
internal static class CodingModes
{
    internal static string Name(CodingMode mode) => mode == CodingMode.Plan ? ExecRootDescriptor.PlanMode : ExecRootDescriptor.BuildMode;

    internal static CodingMode Parse(string name) => name == ExecRootDescriptor.PlanMode ? CodingMode.Plan : CodingMode.Build;
}

internal sealed record CodingProject(
    Guid Id, Guid OwnerUserId, string Name, string DefaultBranch, Guid? DefaultAgentId, Guid? DefaultProviderId,
    string? DefaultModel, string StorageKind, string State, string? MainCommit, long SoftQuotaBytes,
    long Revision, DateTime CreatedAt, DateTime UpdatedAt,
    Harness.Storage.RemoteStorageSettings? Storage = null, Harness.Storage.GitCompatibilityReport? StorageCompatibility = null,
    ProjectLanguageSettings? Language = null)
{
    internal bool IsRemote => Storage is not null;
}

/// <summary>A project as the project list shows it, with what its conversations add up to.
/// <c>Position</c> is its place when the projects have the person's own order (<see cref="ListOrder"/>), as microseconds since 1970.</summary>
internal sealed record CodingProjectListing(CodingProject Project, int ConversationCount, DateTime? LastActivityAt, long? Position);

/// <summary>What a project's list says of a conversation beyond its branch: <c>Running</c> (a queued or running run),
/// <c>NeedsInput</c> (a pending <c>ask_user</c> question: a <c>pending_user_questions</c> row, which the attention list reads,
/// <see cref="AttentionPages"/>), when it was last active, and its place in the person's own order, as for a project.</summary>
internal readonly record struct CodingConversationWork(bool Running, bool NeedsInput, DateTime LastActivityAt, long? Position);

/// <summary>
/// A project's language-pack settings (docs/language-packs.md#project-settings): <c>Packs</c> null =
/// every installed pack applies; <c>FormatOnEdit</c> null = the root's <c>.harness/format.json</c> decides.
/// </summary>
internal sealed record ProjectLanguageSettings(IReadOnlyList<string>? Packs, bool? FormatOnEdit);

/// <summary>One branch/worktree record joined with its live conversation state (when the conversation exists).</summary>
internal sealed record CodingBranch(
    Guid ConversationId, Guid ProjectId, Guid OwnerUserId, Guid AgentId, string BranchName, string BaseCommit,
    Guid? ForkedFromCheckpointId, string Status, string WorktreeState, string? WorktreeError,
    DateTime LastActivityAt, DateTime CreatedAt, bool ConversationExists, CodingMode Mode, long ModeRevision,
    string? SyncOperation, string DefaultBranch, string? Title, string? RenamingDefaultBranch = null,
    Guid? SourceConversationId = null, string? SourceBranch = null)
{
    // An isolated subagent member's branch (docs/design/subagents.md#isolated-worktree-members) is based on, syncs from and is
    // merged into its source: the branch of the coding conversation it was forked from. Every other branch's base is the
    // project's default branch.
    internal string BaseBranch => SourceBranch ?? DefaultBranch;
    internal bool IsMember => SourceConversationId is not null;

    internal ExecRootDescriptor BuildRoot => ExecRootDescriptor.Worktree(OwnerUserId, AgentId, ProjectId, ConversationId, CodingMode.Build);
    internal ExecRootDescriptor ProjectRoot => ExecRootDescriptor.Project(OwnerUserId, AgentId, ProjectId);
}

internal sealed record CodingCheckpoint(
    Guid Id, Guid ConversationId, int Sequence, CodingCheckpointKind Kind, Guid? RunId, int? RunSequence,
    string? RefName, string CommitSha, string TreeSha, string? Label, int FilesChanged, int Insertions,
    int Deletions, IReadOnlyList<string> OmittedFiles, DateTime CreatedAt, bool RefDeleted, Guid? CopiedFromId = null)
{
    /// <summary>The ID that the earlier messages of a branched conversation, and the trailer of its commit, give this checkpoint.</summary>
    internal Guid OriginalId => CopiedFromId ?? Id;

    /// <summary>Where a branched conversation started; the checkpoints before it came with its history.</summary>
    internal bool IsBranchStart => Label is { } label && CodingService.BranchedLabels.Contains(label, StringComparer.Ordinal);

    internal static string KindName(CodingCheckpointKind kind) => kind switch
    {
        CodingCheckpointKind.Base => "base",
        CodingCheckpointKind.Snapshot => "snapshot",
        CodingCheckpointKind.Turn => "turn",
        CodingCheckpointKind.Milestone => "milestone",
        CodingCheckpointKind.Sync => "sync",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static CodingCheckpointKind ParseKind(string text) => text switch
    {
        "base" => CodingCheckpointKind.Base,
        "snapshot" => CodingCheckpointKind.Snapshot,
        "turn" => CodingCheckpointKind.Turn,
        "milestone" => CodingCheckpointKind.Milestone,
        "sync" => CodingCheckpointKind.Sync,
        _ => throw new InvalidOperationException("Stored checkpoint kind is unknown.")
    };
}

internal sealed record CodingRewind(
    Guid Id, Guid ConversationId, Guid CheckpointId, string Scope, string Origin, Guid? TargetRunId,
    int? VisibleThroughRunSequence, string SafetyRef, string SafetyCommit, string PreviousTip, string? ResetTip,
    int RestoredPaths, string State, DateTime CreatedAt);

/// <summary>
/// The open user rewind as the UI names it (API <c>pendingRewind</c>). <see cref="Redoable"/> is false for a
/// files-and-conversation rewind whose redo the user's own sync or milestone ended; it still applies at the next message.
/// </summary>
internal sealed record CodingPendingRewind(Guid RewindId, string Scope, Guid CheckpointId, int Sequence, int RestoredFileCount,
    DateTime CreatedAt, bool Redoable);

internal sealed record CodingDiagnostic(
    Guid Id, Guid ProjectId, Guid? ConversationId, Guid? RunId, string Kind, string Code, string Message,
    int Occurrences, DateTime CreatedAt, DateTime LastSeenAt);

internal sealed record NewCodingCheckpoint(
    Guid Id, Guid ConversationId, CodingCheckpointKind Kind, Guid? RunId, int? RunSequence, string? RefName,
    string CommitSha, string TreeSha, string? Label, int FilesChanged, int Insertions, int Deletions,
    IReadOnlyList<string> OmittedFiles);

internal class CodingConflictException(string message) : Exception(message);

/// <summary>The conversation's last run is still settling its turn commit; the same request succeeds
/// once it has (HTTP 409 <c>turn_settling</c>, which clients retry briefly).</summary>
internal sealed class CodingSettlingException(string message) : CodingConflictException(message);

/// <summary>
/// The coding store: projects, branches, conversation coding state, checkpoints, rewinds and
/// diagnostics. It is also the DB-backed execution-root source (D3: a binding resolves while its
/// worktree exists, also after its conversation was deleted) and the pending-rewind source for
/// turn admission.
/// </summary>
internal sealed class CodingStore(string connectionString) : ICodingRootSource, IPendingConversationRewindSource, IRemoteProjectSource
{
    internal CodingStore(IConfiguration configuration)
        : this(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty."))
    {
    }

    internal string ConnectionString { get; } = connectionString;

    private const string ProjectColumns = """
        p.id, p.owner_user_id, p.name, p.default_branch, p.default_agent_id, p.default_provider_id, p.default_model,
        p.storage_kind, p.state, p.main_commit, p.soft_quota_bytes, p.revision, p.created_at, p.updated_at,
        p.storage_settings::text, p.storage_compatibility::text, p.language_packs, p.format_on_edit
        """;

    private const string BranchColumns = """
        b.conversation_id, b.project_id, b.owner_user_id, b.agent_id, b.branch_name, b.base_commit,
        b.forked_from_checkpoint_id, b.status, b.worktree_state, b.worktree_error, b.last_activity_at, b.created_at,
        cc.conversation_id IS NOT NULL, COALESCE(cc.mode, 'build'), COALESCE(cc.mode_revision, 0), cc.sync_operation,
        p.default_branch, c.title, p.renaming_default_branch, b.source_conversation_id, source.branch_name
        """;

    private const string BranchFrom = """
        project_branches b
        JOIN projects p ON p.id = b.project_id
        LEFT JOIN coding_conversations cc ON cc.conversation_id = b.conversation_id
        LEFT JOIN conversations c ON c.id = b.conversation_id
        LEFT JOIN project_branches source ON source.conversation_id = b.source_conversation_id
        """;

    internal const string CheckpointColumns = """
        k.id, k.conversation_id, k.sequence, k.kind, k.run_id, k.run_sequence, k.ref_name, k.commit_sha, k.tree_sha,
        k.label, k.files_changed, k.insertions, k.deletions, k.omitted_files::text, k.created_at,
        k.ref_deleted_at IS NOT NULL, k.copied_from_id
        """;

    private const string RewindColumns = """
        w.id, w.conversation_id, w.checkpoint_id, w.scope, w.origin, w.target_run_id, w.visible_through_run_sequence,
        w.safety_ref, w.safety_commit, w.previous_tip, w.reset_tip, w.restored_paths, w.state, w.created_at
        """;

    /// <summary>The owner's scope for reads and independent statements (the coding services' own statements use it too).</summary>
    internal Task<OwnerTransaction> ScopeAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);

    /// <summary>The owner's transaction for atomic work; it rolls back unless committed.</summary>
    internal Task<OwnerTransaction> BeginAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        OwnerDb.BeginAsync(ConnectionString, ownerUserId, cancellationToken);

    // ICodingRootSource. A conversation codes in a worktree while its coding row exists; after the
    // conversation is gone the binding keeps resolving (build mode) until the worktree is removed. An isolated subagent
    // member has a coding row of its own, but its effective mode follows its parents' (plan section 6: members of a
    // Plan-mode parent are Plan mode): Plan when any coding conversation up its parent chain is in Plan mode, resolved
    // here, when its run's root is resolved, so a later switch of the parent applies to the member's next run.
    public async Task<CodingRootBinding?> FindCodingConversationAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT b.project_id, CASE WHEN EXISTS (
                    WITH RECURSIVE above(conversation_id, depth) AS (
                        SELECT parent_conversation_id, 1 FROM team_members WHERE conversation_id = @conversation AND owner_user_id = @owner
                        UNION ALL
                        SELECT m.parent_conversation_id, above.depth + 1 FROM team_members m JOIN above ON m.conversation_id = above.conversation_id
                        WHERE above.depth < {ExecutionRootResolver.MaximumSubagentDepth})
                    SELECT 1 FROM above JOIN coding_conversations parent_mode ON parent_mode.conversation_id = above.conversation_id
                    WHERE parent_mode.mode = 'plan') THEN 'plan' ELSE cc.mode END
            FROM project_branches b
            LEFT JOIN coding_conversations cc ON cc.conversation_id = b.conversation_id
            WHERE b.conversation_id = @conversation AND b.owner_user_id = @owner
              AND (cc.conversation_id IS NOT NULL OR b.worktree_state <> 'removed');
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var mode = reader.IsDBNull(1) ? CodingMode.Build : CodingModes.Parse(reader.GetString(1));
        return new(reader.GetGuid(0), conversationId, mode);
    }

    public async Task<Guid?> FindSubagentParentAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT parent_conversation_id FROM team_members WHERE conversation_id = @conversation AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid parent ? parent : null;
    }

    /// <summary>
    /// SQL predicate (one boolean) true when the conversation named by <paramref name="conversation"/>
    /// codes in a project, directly or as a subagent member below a coding conversation at any depth
    /// (a shared member of a shared member works in the worktree two levels up).
    /// </summary>
    internal static string IsCodingConversationSql(string conversation) => $"""
        EXISTS(WITH RECURSIVE {ParentChainSql(conversation)}
            SELECT 1 FROM parent_chain JOIN coding_conversations coding ON coding.conversation_id = parent_chain.conversation_id)
        """;

    /// <summary>
    /// A recursive CTE <c>parent_chain(conversation_id, depth)</c> (after <c>WITH RECURSIVE</c>): the conversation itself at
    /// depth 0, then its subagent parents, bounded like <see cref="ExecutionRootResolver"/>'s walk.
    /// </summary>
    internal static string ParentChainSql(string conversation) => $"""
        parent_chain(conversation_id, depth) AS (
            SELECT {conversation}::uuid, 0
            UNION ALL
            SELECT m.parent_conversation_id, parent_chain.depth + 1
            FROM team_members m JOIN parent_chain ON m.conversation_id = parent_chain.conversation_id
            WHERE parent_chain.depth < {ExecutionRootResolver.MaximumSubagentDepth})
        """;

    /// <summary>
    /// A recursive CTE <c>subtree(conversation_id, shared, depth)</c> (after <c>WITH RECURSIVE</c>): every subagent below the
    /// conversation, bounded like <see cref="ParentChainSql"/>; <c>shared</c> while no isolated member lies in between, so it
    /// works in the conversation's own worktree.
    /// </summary>
    internal static string SubtreeSql(string conversation) => $"""
        subtree(conversation_id, shared, depth) AS (
            SELECT m.conversation_id, m.isolation = 'shared', 1 FROM team_members m WHERE m.parent_conversation_id = {conversation}
            UNION ALL
            SELECT m.conversation_id, subtree.shared AND m.isolation = 'shared', subtree.depth + 1
            FROM team_members m JOIN subtree ON m.parent_conversation_id = subtree.conversation_id
            WHERE subtree.depth < {ExecutionRootResolver.MaximumSubagentDepth})
        """;

    /// <summary>
    /// For the tool catalogue: whether the conversation codes in a project, and whether in a worktree of its own (a coding
    /// conversation, or an isolated subagent member; a shared member works in its parent's).
    /// </summary>
    internal static async Task<(bool Coding, bool OwnWorktree)> CodingCatalogAsync(string connectionString, Guid ownerUserId,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {IsCodingConversationSql("@conversation")},
                EXISTS(SELECT 1 FROM coding_conversations own WHERE own.conversation_id = @conversation);
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    // Projects ---------------------------------------------------------------------------------

    /// <summary>
    /// Inserts the project row (state <c>creating</c>) and seeds the project's default deny rules
    /// in one transaction; <see cref="CompleteProjectAsync"/> marks it ready once git is set up.
    /// </summary>
    internal async Task<CodingProject> InsertProjectAsync(Guid ownerUserId, string name, string defaultBranch,
        Guid? defaultAgentId, Guid? defaultProviderId, string? defaultModel, CancellationToken cancellationToken,
        Harness.Storage.RemoteStorageSettings? storage = null)
    {
        await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Before anything is mounted, and again here where the row is stored: the location must be within an approved root.
        if (storage is not null) await RemoteRoots.RequireCoveredAsync(connection, transaction, ownerUserId, storage, cancellationToken);
        CodingProject project;
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO projects AS p(id, owner_user_id, name, default_branch, default_agent_id, default_provider_id,
                default_model, state, storage_kind, storage_settings)
            SELECT @id, @owner, @name, @branch, @agent, @provider, @model, 'creating', @storage_kind, @storage_settings::jsonb
            WHERE (@agent IS NULL OR EXISTS(SELECT 1 FROM agents WHERE id = @agent AND owner_user_id = @owner))
              AND (@provider IS NULL OR EXISTS(SELECT 1 FROM providers WHERE id = @provider AND (owner_user_id IS NULL OR owner_user_id = @owner)))
            ON CONFLICT DO NOTHING
            RETURNING {ProjectColumns};
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("name", name);
            command.Parameters.AddWithValue("branch", defaultBranch);
            command.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Uuid) { Value = (object?)defaultAgentId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("provider", NpgsqlDbType.Uuid) { Value = (object?)defaultProviderId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = (object?)defaultModel ?? DBNull.Value });
            command.Parameters.AddWithValue("storage_kind", storage?.Kind ?? "local");
            command.Parameters.Add(new NpgsqlParameter("storage_settings", NpgsqlDbType.Text)
            {
                Value = storage is null ? DBNull.Value : JsonSerializer.Serialize(storage, StorageJson)
            });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                await using var check = new NpgsqlCommand(
                    "SELECT EXISTS(SELECT 1 FROM projects WHERE owner_user_id = @owner AND lower(name) = lower(@name));",
                    connection, transaction);
                check.Parameters.AddWithValue("owner", ownerUserId);
                check.Parameters.AddWithValue("name", name);
                throw await check.ExecuteScalarAsync(cancellationToken) is true
                    ? new CodingConflictException("A project with this name already exists.")
                    : new KeyNotFoundException("The default agent or provider was not found.");
            }
            project = ReadProject(reader, 0);
        }
        await DenyRuleStore.SeedProjectDefaultsAsync(connection, transaction, ownerUserId, project.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return project;
    }

    /// <summary>
    /// Marks a project ready once git is set up and, in the same transaction, moves the conversation it was created from
    /// into it (<see cref="ProjectFromConversation.MoveAsync"/>): a refused move leaves the project unfinished, to be discarded.
    /// </summary>
    internal async Task CompleteProjectAsync(Guid ownerUserId, Guid projectId, string mainCommit, CancellationToken cancellationToken,
        ProjectFromConversation.Conversation? moving = null, string? movedRoot = null)
    {
        await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE projects SET state = 'ready', main_commit = @main, updated_at = clock_timestamp(), revision = revision + 1
            WHERE id = @id AND owner_user_id = @owner AND state = 'creating';
            INSERT INTO coding_maintenance(project_id, task, due_at)
            SELECT @id, task, clock_timestamp() + interval '1 hour'
            FROM unnest(ARRAY['pack','retention','reconcile','reclaim','measure']) task
            ON CONFLICT DO NOTHING;
            """, connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("main", mainCommit);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (moving is not null)
            await ProjectFromConversation.MoveAsync(connection, ownerDb.Transaction, ownerUserId, projectId, moving, movedRoot, cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
    }

    internal async Task SetStorageCompatibilityAsync(Guid ownerUserId, Guid projectId, Harness.Storage.GitCompatibilityReport report,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "UPDATE projects SET storage_compatibility = @report::jsonb WHERE id = @id AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("report", JsonSerializer.Serialize(report, StorageJson));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // IRemoteProjectSource: remote projects for the storage monitor and the tree gate. Mount health is
    // infrastructure with no owner of its own, so the monitor visits each active owner who has such a project.
    public async Task<IReadOnlyList<RemoteProject>> ListAsync(CancellationToken cancellationToken)
    {
        var projects = new List<RemoteProject>();
        foreach (var owner in await AccountDirectory.OwnersWithRemoteProjectsAsync(ConnectionString, cancellationToken))
        {
            await using var ownerDb = await ScopeAsync(owner, cancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT id, storage_settings::text FROM projects WHERE owner_user_id = @owner AND storage_kind <> 'local' AND state = 'ready' AND deletion_claimed_at IS NULL ORDER BY id;",
                ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                projects.Add(ReadRemoteProject(owner, reader.GetGuid(0), reader.GetString(1)));
        }
        return projects;
    }

    // One unreadable row is that project's problem only (ProjectStorage reports it offline with the
    // reason); it must not fail the listing every other project's monitoring depends on.
    private static RemoteProject ReadRemoteProject(Guid owner, Guid projectId, string settings)
    {
        try
        {
            return JsonSerializer.Deserialize<Harness.Storage.RemoteStorageSettings>(settings, StorageJson) is { } parsed
                ? new(owner, projectId, parsed)
                : new(owner, projectId, null, "the stored settings are empty");
        }
        catch (JsonException failure)
        {
            return new(owner, projectId, null, TextBounds.BoundDiagnostic(failure.Message, 200));
        }
    }

    public async Task<RemoteProject?> FindAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT storage_settings::text FROM projects WHERE id = @id AND owner_user_id = @owner AND storage_kind <> 'local';",
            ownerDb.Connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is string settings
            ? ReadRemoteProject(ownerUserId, projectId, settings)
            : null;
    }

    /// <summary>
    /// The owner's projects by name, each with the number of its conversations and when one of them was last active: its
    /// newest turn's start, else its creation, as in the chat list (<see cref="ConversationDirectory.LastActivitySql"/>).
    /// The conversations are those the project's list shows: existing ones, without isolated subagents' own. No git call.
    /// </summary>
    internal async Task<IReadOnlyList<CodingProjectListing>> ListProjectsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {ProjectColumns}, COALESCE(work.conversations, 0), work.last_activity_at,
                CASE WHEN {ListOrder.Projects.OwnSql} THEN COALESCE(p.list_position, p.created_at) END
            FROM projects p
            LEFT JOIN (
                SELECT b.project_id, count(*)::integer AS conversations, max({ConversationDirectory.LastActivitySql}) AS last_activity_at
                FROM project_branches b
                JOIN conversations c ON c.id = b.conversation_id
                WHERE b.owner_user_id = @owner AND b.source_conversation_id IS NULL
                GROUP BY b.project_id
            ) work ON work.project_id = p.id
            WHERE p.owner_user_id = @owner ORDER BY lower(p.name), p.id;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var projects = new List<CodingProjectListing>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            projects.Add(new(ReadProject(reader, 0), reader.GetInt32(18), reader.IsDBNull(19) ? null : reader.GetDateTime(19),
                reader.IsDBNull(20) ? null : ListOrder.Microseconds(reader.GetDateTime(20))));
        return projects;
    }

    internal async Task<CodingProject?> GetProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            $"SELECT {ProjectColumns} FROM projects p WHERE p.id = @id AND p.owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadProject(reader, 0) : null;
    }

    /// <summary>Applies the settings; <paramref name="expectedRevision"/> guards against lost updates.</summary>
    internal async Task<CodingProject?> UpdateProjectAsync(Guid ownerUserId, Guid projectId, long expectedRevision,
        string name, Guid? defaultAgentId, Guid? defaultProviderId, string? defaultModel, long softQuotaBytes,
        CancellationToken cancellationToken, ProjectLanguageSettings? language = null)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            UPDATE projects p SET name = @name, default_agent_id = @agent, default_provider_id = @provider,
                default_model = @model, soft_quota_bytes = @quota,
                language_packs = CASE WHEN @set_language THEN @language_packs ELSE p.language_packs END,
                format_on_edit = CASE WHEN @set_language THEN @format_on_edit ELSE p.format_on_edit END,
                revision = p.revision + 1, updated_at = clock_timestamp()
            WHERE p.id = @id AND p.owner_user_id = @owner AND p.revision = @revision
              AND (@agent IS NULL OR EXISTS(SELECT 1 FROM agents WHERE id = @agent AND owner_user_id = @owner))
              AND (@provider IS NULL OR EXISTS(SELECT 1 FROM providers WHERE id = @provider AND (owner_user_id IS NULL OR owner_user_id = @owner)))
            RETURNING {ProjectColumns};
            """, connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("revision", expectedRevision);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Uuid) { Value = (object?)defaultAgentId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("provider", NpgsqlDbType.Uuid) { Value = (object?)defaultProviderId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = (object?)defaultModel ?? DBNull.Value });
        command.Parameters.AddWithValue("quota", softQuotaBytes);
        AddLanguage(command, language);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) return ReadProject(reader, 0);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new CodingConflictException("A project with this name already exists.");
        }
        var current = await GetProjectAsync(ownerUserId, projectId, cancellationToken);
        if (current is null) return null;
        throw current.Revision != expectedRevision
            ? new CodingConflictException("The project changed since it was read; reload it and retry.")
            : new KeyNotFoundException("The default agent or provider was not found.");
    }

    /// <summary>
    /// Deletes the project's rows (its branches, checkpoints and diagnostics cascade). Refused while
    /// a channel binding targets the project (the binding's owner decides whether to detach or
    /// remove it) or any conversation of the project still exists: conversations are deleted
    /// through their own settled deletion (processes, browsers), never bypassed here. Returns false
    /// when absent.
    /// </summary>
    internal async Task<bool> DeleteProjectRowsAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeDelete = null)
    {
        if (beforeDelete is not null)
        {
            // Claim, work, revalidate: the external step (a remote unmount) runs with no lock held. The
            // claim stops new conversations and the storage monitor; whatever targeted the project
            // meanwhile is found by the second check, which leaves the project in place.
            await using (var claim = await BeginAsync(ownerUserId, cancellationToken))
            {
                try
                {
                    if (!await LockDeletableProjectAsync(claim.Connection, claim.Transaction, ownerUserId, projectId, cancellationToken)) return false;
                }
                catch (CodingConflictException)
                {
                    // Refused before anything was unmounted: a mark an interrupted deletion left goes too, or the
                    // project would stay hidden from the storage monitor, maintenance and new conversations.
                    await claim.DisposeAsync();
                    await ReleaseProjectDeletionAsync(ownerUserId, projectId);
                    throw;
                }
                await using var mark = new NpgsqlCommand(
                    "UPDATE projects SET deletion_claimed_at = clock_timestamp() WHERE id = @id AND owner_user_id = @owner;",
                    claim.Connection, claim.Transaction);
                mark.Parameters.AddWithValue("id", projectId);
                mark.Parameters.AddWithValue("owner", ownerUserId);
                await mark.ExecuteNonQueryAsync(cancellationToken);
                await claim.CommitAsync(cancellationToken);
            }
            try { await beforeDelete(cancellationToken); }
            catch
            {
                await ReleaseProjectDeletionAsync(ownerUserId, projectId);
                throw;
            }
        }
        try
        {
            await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            if (!await LockDeletableProjectAsync(connection, transaction, ownerUserId, projectId, cancellationToken)) return false;
            await using (var delete = new NpgsqlCommand(
                             "DELETE FROM projects WHERE id = @id AND owner_user_id = @owner;", connection, transaction))
            {
                delete.Parameters.AddWithValue("id", projectId);
                delete.Parameters.AddWithValue("owner", ownerUserId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch when (beforeDelete is not null)
        {
            await ReleaseProjectDeletionAsync(ownerUserId, projectId);
            throw;
        }
    }

    private async Task ReleaseProjectDeletionAsync(Guid ownerUserId, Guid projectId)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, CancellationToken.None);
        await using var command = new NpgsqlCommand(
            "UPDATE projects SET deletion_claimed_at = NULL WHERE id = @id AND owner_user_id = @owner;", ownerDb.Connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    // Why the project cannot be deleted whatever happens to its conversations: channel bindings that target it.
    private static async Task<string?> BindingBlockerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var bindings = new NpgsqlCommand("""
            SELECT count(*), string_agg(display_name, ', ' ORDER BY display_name, id) FILTER (WHERE rank <= 3)
            FROM (SELECT display_name, id, row_number() OVER (ORDER BY display_name, id) AS rank
                  FROM channel_bindings WHERE project_id = @id AND owner_user_id = @owner) targeting;
            """, connection, transaction);
        bindings.Parameters.AddWithValue("id", projectId);
        bindings.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await bindings.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var count = reader.GetInt64(0);
        return count == 0 ? null
            : $"The project is the target of {count} channel binding(s) ({reader.GetString(1)}{(count > 3 ? ", …" : "")}); " +
              "remove the project from those bindings or delete them first (Channel Bindings).";
    }

    /// <summary>
    /// What would refuse the project's deletion even with every conversation gone (read before a client deletes the
    /// conversations for it, so nothing is deleted for a project that then stays). Advisory: the deletion checks again.
    /// </summary>
    internal async Task<string?> ProjectDeletionBlockerAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        return await BindingBlockerAsync(ownerDb.Connection, null, ownerUserId, projectId, cancellationToken);
    }

    private static async Task<bool> LockDeletableProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using (var lockProject = new NpgsqlCommand(
                         "SELECT 1 FROM projects WHERE id = @id AND owner_user_id = @owner FOR UPDATE;", connection, transaction))
        {
            lockProject.Parameters.AddWithValue("id", projectId);
            lockProject.Parameters.AddWithValue("owner", ownerUserId);
            if (await lockProject.ExecuteScalarAsync(cancellationToken) is null) return false;
        }
        // A binding that sets project_id holds KEY SHARE on the project row until it commits, so
        // after the lock above this read sees every binding that targets the project.
        if (await BindingBlockerAsync(connection, transaction, ownerUserId, projectId, cancellationToken) is { } blocker)
            throw new CodingConflictException(blocker);
        await using (var live = new NpgsqlCommand("""
            SELECT count(*) FROM coding_conversations WHERE project_id = @id AND owner_user_id = @owner;
            """, connection, transaction))
        {
            live.Parameters.AddWithValue("id", projectId);
            live.Parameters.AddWithValue("owner", ownerUserId);
            var count = (long)(await live.ExecuteScalarAsync(cancellationToken))!;
            if (count > 0)
                throw new CodingConflictException(
                    $"The project still has {count} conversation(s); delete them first (their deletion settles their commands and browsers).");
        }
        return true;
    }

    /// <summary>True while the conversation (or a subagent below it) has a queued/running run, or background work is unsettled.</summary>
    internal static string ActiveWorkSql(string conversation) => $"""
        EXISTS(SELECT 1 FROM runs active_run WHERE active_run.conversation_id = {conversation}
            AND active_run.status IN ('queued', 'running'))
        OR {UnsettledJobsSql(conversation)}
        OR {SubagentWorkSql(conversation)}
        OR EXISTS(SELECT 1 FROM coding_terminals open_terminal WHERE open_terminal.conversation_id = {conversation})
        OR EXISTS(SELECT 1 FROM coding_conversations git_claim WHERE git_claim.conversation_id = {conversation}
            AND git_claim.git_operation_id IS NOT NULL)
        """;

    private static string UnsettledJobsSql(string conversation) => $"""
        EXISTS(SELECT 1 FROM exec_jobs active_job WHERE active_job.conversation_id = {conversation}
            AND (active_job.status IN ('queued', 'running')
                 OR (active_job.started_at IS NOT NULL AND active_job.process_settled_at IS NULL)))
        """;

    /// <summary>
    /// True while a subagent below the conversation, at any depth, has an unsettled activation, or (with
    /// <paramref name="commands"/>) one that works in the conversation's worktree has an unsettled background command. Its
    /// own children alone do not tell: the activation of a subagent that waits for its subagents is settled while they work.
    /// </summary>
    internal static string SubagentWorkSql(string conversation, bool commands = true) => $"""
        EXISTS(WITH RECURSIVE {SubtreeSql(conversation)}
            SELECT 1 FROM subtree WHERE EXISTS(SELECT 1 FROM subagent_tasks active_member
                    WHERE active_member.child_conversation_id = subtree.conversation_id AND active_member.settled_at IS NULL)
                {(commands ? $"OR (subtree.shared AND {UnsettledJobsSql("subtree.conversation_id")})" : "")})
        """;

    // Branches and coding conversations -----------------------------------------------------------

    /// <summary>
    /// Creates the conversation (with the project's pinned provider/model, when set) and its coding
    /// rows in one transaction. The worktree is created afterwards (state <c>pending</c>).
    /// </summary>
    internal async Task<CodingBranch> InsertConversationAsync(Guid ownerUserId, CodingProject project, Guid agentId,
        string title, string baseCommit, Guid? forkedFromCheckpointId, CancellationToken cancellationToken, int? subagentNumber = null)
    {
        var conversationId = Guid.NewGuid();
        await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO conversations(id, owner_user_id, agent_id, title, provider_id, selected_model, subagent_number)
            -- A fork goes on with the number of subagents the user set for the conversation it comes from.
            SELECT @id, @owner, a.id, @title, @provider, @model, COALESCE(@subagent_number, (SELECT source.subagent_number
                FROM coding_checkpoints point JOIN conversations source ON source.id = point.conversation_id WHERE point.id = @fork))
            FROM agents a WHERE a.id = @agent AND a.owner_user_id = @owner;
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", conversationId);
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("agent", agentId);
            insert.Parameters.AddWithValue("title", title);
            insert.Parameters.Add(new NpgsqlParameter("provider", NpgsqlDbType.Uuid) { Value = (object?)project.DefaultProviderId ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text) { Value = (object?)project.DefaultModel ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("subagent_number", NpgsqlDbType.Smallint) { Value = (object?)(short?)subagentNumber ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("fork", NpgsqlDbType.Uuid) { Value = (object?)forkedFromCheckpointId ?? DBNull.Value });
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new KeyNotFoundException("The agent was not found.");
        }
        if (!await TryInsertCodingRowsAsync(connection, transaction, ownerUserId, project.Id, conversationId, agentId, title,
                baseCommit, forkedFromCheckpointId, cancellationToken))
            throw new CodingConflictException("The project is not ready for new conversations.");
        await transaction.CommitAsync(cancellationToken);
        return await GetBranchAsync(ownerUserId, conversationId, cancellationToken)
               ?? throw new InvalidOperationException("The created coding conversation was not found.");
    }

    /// <summary>
    /// Makes an existing conversation (inserted in the same transaction) a coding conversation of
    /// a ready project: its branch record (<c>harness/&lt;slug of branchTitle&gt;-&lt;id8&gt;</c>, worktree
    /// <c>pending</c>) and its live coding state. No git work: the branch ref and worktree are
    /// created lazily (<see cref="CodingService.EnsureWorktreeAsync"/>). A null
    /// <paramref name="baseCommit"/> starts at the project's recorded default-branch commit
    /// (<c>main_commit</c>, which the upstream fetch keeps equal to the default branch). False when
    /// the project is missing, another owner's or not ready.
    /// </summary>
    internal static async Task<bool> TryInsertCodingRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid projectId, Guid conversationId, Guid agentId, string branchTitle, string? baseCommit,
        Guid? forkedFromCheckpointId, CancellationToken cancellationToken, string? branchName = null, Guid? sourceConversationId = null)
    {
        // An isolated subagent member (SubagentWorktrees) names its branch and its source conversation.
        await using var coding = new NpgsqlCommand("""
            INSERT INTO project_branches(conversation_id, project_id, owner_user_id, agent_id, branch_name, base_commit,
                forked_from_checkpoint_id, worktree_state, source_conversation_id)
            SELECT @id, p.id, @owner, @agent, @branch, COALESCE(@base, p.main_commit), @fork, 'pending', @source
            FROM projects p WHERE p.id = @project AND p.owner_user_id = @owner AND p.state = 'ready' AND p.deletion_claimed_at IS NULL;
            INSERT INTO coding_conversations(conversation_id, owner_user_id, project_id)
            SELECT @id, @owner, @project WHERE EXISTS(SELECT 1 FROM project_branches WHERE conversation_id = @id);
            """, connection, transaction);
        coding.Parameters.AddWithValue("id", conversationId);
        coding.Parameters.AddWithValue("owner", ownerUserId);
        coding.Parameters.AddWithValue("agent", agentId);
        coding.Parameters.AddWithValue("project", projectId);
        coding.Parameters.AddWithValue("branch", branchName ?? CodingSchema.BranchName(branchTitle, conversationId));
        coding.Parameters.Add(new NpgsqlParameter("source", NpgsqlDbType.Uuid) { Value = (object?)sourceConversationId ?? DBNull.Value });
        coding.Parameters.Add(new NpgsqlParameter("base", NpgsqlDbType.Text) { Value = (object?)baseCommit ?? DBNull.Value });
        coding.Parameters.Add(new NpgsqlParameter("fork", NpgsqlDbType.Uuid) { Value = (object?)forkedFromCheckpointId ?? DBNull.Value });
        return await coding.ExecuteNonQueryAsync(cancellationToken) == 2;
    }

    internal async Task<CodingBranch?> GetBranchAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            $"SELECT {BranchColumns} FROM {BranchFrom} WHERE b.conversation_id = @id AND b.owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadBranch(reader, 0) : null;
    }

    internal async Task<IReadOnlyList<CodingBranch>> ListBranchesAsync(Guid ownerUserId, Guid projectId, bool includeRetired,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {BranchColumns} FROM {BranchFrom}
            WHERE b.project_id = @project AND b.owner_user_id = @owner AND (@retired OR b.retired_at IS NULL)
            ORDER BY b.created_at DESC, b.conversation_id;
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("retired", includeRetired);
        var branches = new List<CodingBranch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) branches.Add(ReadBranch(reader, 0));
        return branches;
    }

    /// <summary>What the Projects section says of a project's conversations beyond their branches, for its whole list in one query.</summary>
    internal async Task<IReadOnlyDictionary<Guid, CodingConversationWork>> ListConversationWorkAsync(Guid ownerUserId,
        Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT b.conversation_id, work.running, question.pending, {ListOrder.ProjectConversations.Activity},
                CASE WHEN {ListOrder.ProjectConversations.OwnSql} THEN COALESCE(b.list_position, b.created_at) END
            FROM {ListOrder.ProjectConversations.From}
            CROSS JOIN LATERAL (SELECT EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id = b.conversation_id
                AND r.status IN ('queued', 'running')) AS running) work
            CROSS JOIN LATERAL (SELECT EXISTS(SELECT 1 FROM pending_user_questions q WHERE q.conversation_id = b.conversation_id
                AND q.owner_user_id = b.owner_user_id) AS pending) question
            WHERE {ListOrder.ProjectConversations.Where};
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var conversations = new Dictionary<Guid, CodingConversationWork>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            conversations[reader.GetGuid(0)] = new(reader.GetBoolean(1), reader.GetBoolean(2), reader.GetDateTime(3),
                reader.IsDBNull(4) ? null : ListOrder.Microseconds(reader.GetDateTime(4)));
        return conversations;
    }

    /// <summary>
    /// Records that the turn commit of a channel-originated run was attempted, releasing its final
    /// channel reply (<see cref="CodingChannelReplies"/>). Runs from other surfaces need no record.
    /// </summary>
    internal async Task RecordTurnSettledAsync(Guid ownerUserId, Guid runId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO coding_turn_settlements(run_id)
            SELECT id FROM runs WHERE id = @run AND owner_user_id = @owner AND channel_origin_event_id IS NOT NULL
            ON CONFLICT DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<string?> NotifiedTipAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT notified_tip FROM project_branches WHERE conversation_id = @id AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    internal async Task SetNotifiedTipAsync(Guid ownerUserId, Guid conversationId, string tip, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "UPDATE project_branches SET notified_tip = @tip WHERE conversation_id = @id AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("tip", tip);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task SetDefaultBranchAsync(Guid ownerUserId, Guid projectId, string defaultBranch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "UPDATE projects SET default_branch = @branch WHERE id = @id AND owner_user_id = @owner AND state = 'creating';", connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("branch", defaultBranch);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task SetWorktreeStateAsync(Guid ownerUserId, Guid conversationId, string state, string? error, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        // A removed worktree's project-diagnostics cache goes with it (docs/language-packs.md#project-wide-diagnostics).
        await using var command = new NpgsqlCommand($"""
            UPDATE project_branches SET worktree_state = @state, worktree_error = @error
            WHERE conversation_id = @id AND owner_user_id = @owner;
            {ProjectDiagnosticsStore.DeleteSql} AND @state = 'removed';
            """, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text)
        {
            Value = error is null ? DBNull.Value : TextBounds.BoundDiagnostic(error, CodingSchema.MaximumDiagnosticMessageLength)
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Switches the mode under the conversation lock; refused while a turn is active or queued, and to Plan while a
    /// subagent of the conversation is unsettled. Returns the unchanged mode with the running
    /// background jobs and open Build-mode terminals that block a switch to Plan. Check the
    /// caller's confirmation on the first pass, then the actual cancellations on the second.
    /// Terminals always block until their closure has been confirmed.
    /// </summary>
    internal async Task<(CodingMode Mode, long Revision, IReadOnlyList<Guid> RunningJobs, IReadOnlyList<Guid> OpenTerminals)> SetModeAsync(
        Guid ownerUserId, Guid conversationId, CodingMode mode, long? expectedRevision, CancellationToken cancellationToken,
        CodingPlanConfirmation? confirmation = null, IReadOnlySet<Guid>? cancelledJobs = null)
    {
        await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        string current;
        long revision;
        await using (var read = new NpgsqlCommand("""
            SELECT cc.mode, cc.mode_revision FROM coding_conversations cc
            JOIN conversations c ON c.id = cc.conversation_id AND c.owner_user_id = cc.owner_user_id
            WHERE cc.conversation_id = @id AND cc.owner_user_id = @owner
            FOR UPDATE OF cc, c;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("id", conversationId);
            read.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new KeyNotFoundException("Coding conversation was not found.");
            current = reader.GetString(0);
            revision = reader.GetInt64(1);
        }
        if (expectedRevision is { } expected && expected != revision)
            throw new CodingConflictException("The conversation's mode changed since it was read; reload and retry.");
        var target = CodingModes.Name(mode);
        if (current == target)
        {
            if (confirmation is not null) throw new CodingConflictException("Plan mode is already active. No jobs or terminals were stopped.");
            return (mode, revision, [], []);
        }
        await using (var active = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id = @id AND status IN ('queued', 'running')),
                {SubagentWorkSql("@id")};
            SELECT id, status FROM exec_jobs WHERE conversation_id = @id
                AND (status IN ('queued', 'running') OR (started_at IS NOT NULL AND process_settled_at IS NULL))
            ORDER BY created_at, id;
            SELECT id FROM coding_terminals WHERE conversation_id = @id AND mode = 'build' ORDER BY created_at, id;
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("id", conversationId);
            await using var reader = await active.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetBoolean(0))
                throw new CodingConflictException(
                    "The conversation has an active or queued turn. Its mode is fixed for that turn; wait for it to finish or stop it, then switch.");
            // A member's run keeps the mode (and the write access) it started with, like a turn: Plan would not hold
            // while it, or a background command it left running in this worktree, works. Rewinds refuse on the same condition.
            if (mode == CodingMode.Plan && reader.GetBoolean(1))
                throw new CodingConflictException(
                    "A subagent of this conversation, or a background command it started, is still working with the Build-mode access it started with. Wait for it to finish or stop it, then switch to Plan.");
            await reader.NextResultAsync(cancellationToken);
            var jobs = new List<Guid>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (cancelledJobs?.Contains(id) == true && reader.GetString(1) == "cancelled") continue;
                jobs.Add(id);
            }
            await reader.NextResultAsync(cancellationToken);
            var terminals = new List<Guid>();
            while (await reader.ReadAsync(cancellationToken)) terminals.Add(reader.GetGuid(0));
            // Check even when all the work disappeared. A stale agreement must not change mode.
            if (confirmation is not null && (!confirmation.Jobs.SetEquals(jobs) || !confirmation.Terminals.SetEquals(terminals)))
                throw new CodingConflictException(
                    "The background jobs or terminals changed. Nothing was stopped. Choose Plan again to review the current work.");
            if (mode == CodingMode.Plan && (jobs.Count > 0 || terminals.Count > 0))
            {
                if (cancelledJobs is not null)
                    throw new CodingConflictException(
                        "The mode is unchanged. Jobs or terminals still block Plan after cleanup. Review the current work before switching again.");
                return (CodingModes.Parse(current), revision, jobs, terminals);
            }
        }
        await using (var update = new NpgsqlCommand("""
            UPDATE coding_conversations SET mode = @mode, mode_revision = mode_revision + 1, mode_changed_at = clock_timestamp()
            WHERE conversation_id = @id RETURNING mode_revision;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", conversationId);
            update.Parameters.AddWithValue("mode", target);
            revision = (long)(await update.ExecuteScalarAsync(cancellationToken))!;
        }
        await transaction.CommitAsync(cancellationToken);
        return (mode, revision, [], []);
    }

    internal async Task SetSyncOperationAsync(Guid ownerUserId, Guid conversationId, string? operation, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations SET sync_operation = @operation,
                sync_started_at = CASE WHEN @operation IS NULL THEN NULL ELSE clock_timestamp() END
            WHERE conversation_id = @id AND owner_user_id = @owner;
            """, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add(new NpgsqlParameter("operation", NpgsqlDbType.Text) { Value = (object?)operation ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Checkpoints --------------------------------------------------------------------------------

    internal async Task<CodingCheckpoint> InsertCheckpointAsync(Guid ownerUserId, NewCodingCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            WITH inserted AS (
                INSERT INTO coding_checkpoints AS k(id, conversation_id, sequence, kind, run_id, run_sequence, ref_name,
                    commit_sha, tree_sha, label, files_changed, insertions, deletions, omitted_files)
                SELECT @id, @conversation,
                    COALESCE((SELECT max(sequence) FROM coding_checkpoints WHERE conversation_id = @conversation), 0) + 1,
                    @kind, @run, @run_sequence, @ref, @commit, @tree, @label, @files, @insertions, @deletions, @omitted::jsonb
                RETURNING {CheckpointColumns}
            ), touched AS (
                UPDATE project_branches SET last_activity_at = clock_timestamp() WHERE conversation_id = @conversation
            ), counted AS (
                UPDATE projects SET snapshots_since_pack = snapshots_since_pack + 1
                WHERE @kind = 'snapshot' AND id = (SELECT project_id FROM project_branches WHERE conversation_id = @conversation)
            )
            SELECT * FROM inserted;
            """, connection);
        command.Parameters.AddWithValue("id", checkpoint.Id);
        command.Parameters.AddWithValue("conversation", checkpoint.ConversationId);
        command.Parameters.AddWithValue("kind", CodingCheckpoint.KindName(checkpoint.Kind));
        command.Parameters.Add(new NpgsqlParameter("run", NpgsqlDbType.Uuid) { Value = (object?)checkpoint.RunId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("run_sequence", NpgsqlDbType.Integer) { Value = (object?)checkpoint.RunSequence ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("ref", NpgsqlDbType.Text) { Value = (object?)checkpoint.RefName ?? DBNull.Value });
        command.Parameters.AddWithValue("commit", checkpoint.CommitSha);
        command.Parameters.AddWithValue("tree", checkpoint.TreeSha);
        command.Parameters.Add(new NpgsqlParameter("label", NpgsqlDbType.Text) { Value = (object?)checkpoint.Label ?? DBNull.Value });
        command.Parameters.AddWithValue("files", checkpoint.FilesChanged);
        command.Parameters.AddWithValue("insertions", checkpoint.Insertions);
        command.Parameters.AddWithValue("deletions", checkpoint.Deletions);
        command.Parameters.AddWithValue("omitted", JsonSerializer.Serialize(checkpoint.OmittedFiles));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Checkpoint was not recorded.");
        return ReadCheckpoint(reader, 0);
    }

    internal async Task<CodingCheckpoint?> GetCheckpointAsync(Guid ownerUserId, Guid conversationId, Guid checkpointId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        // Also by the original's ID, which the earlier messages of a branched conversation name.
        await using var command = new NpgsqlCommand($"""
            SELECT {CheckpointColumns} FROM coding_checkpoints k
            WHERE k.conversation_id = @conversation AND (k.id = @id OR k.copied_from_id = @id) ORDER BY k.id = @id DESC, k.sequence LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("id", checkpointId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCheckpoint(reader, 0) : null;
    }

    // The checkpoint (files) that holds the files as they were at "target": a turn (created_at, id), the time up to which
    // rewinds and checkpoints without a turn of this conversation count (before), how much of that turn itself does
    // (through, the sequence of its last stored row that counts, or null), and a time after which nothing counts (cap). For
    // edit and resend, and for a branch (BranchPointFiles). A checkpoint from before the person's own sync was restored as it is on
    // the synced branch (CodingService.SyncedCounterpartAsync), at synced_commit. What the agent restores, which may be one path of
    // many, is in the checkpoint after it, if it changed anything.
    internal const string FilesAtTargetSql = """
        recorded AS (
            SELECT k.id, k.created_at FROM coding_checkpoints k, target
            WHERE k.conversation_id = @conversation AND k.created_at < target.cap
              AND (k.kind = 'base' OR (k.run_id IS NULL AND k.created_at < target.before)
                   OR EXISTS(SELECT 1 FROM runs earlier WHERE earlier.id = k.run_id AND earlier.conversation_id = @conversation
                       AND (earlier.created_at, earlier.id) < (target.created_at, target.id))
                   OR (k.run_id = target.id AND target.through IS NOT NULL AND k.kind <> 'turn'
                       AND COALESCE(k.run_sequence <= target.through, k.created_at < target.before))
                   OR (NOT EXISTS(SELECT 1 FROM runs own WHERE own.id = k.run_id AND own.conversation_id = @conversation)
                       AND k.created_at < target.before))
            ORDER BY k.sequence DESC LIMIT 1
        ), restored AS (
            SELECT w.checkpoint_id AS id, w.created_at, CASE WHEN EXISTS(SELECT 1 FROM coding_checkpoints sync, coding_checkpoints k
                    WHERE sync.conversation_id = @conversation AND sync.run_id IS NULL AND sync.kind = 'sync' AND sync.created_at < w.created_at
                      AND k.id = w.checkpoint_id AND sync.sequence > k.sequence) THEN COALESCE(w.reset_tip, w.previous_tip) END AS synced_commit
            FROM coding_rewinds w, target
            WHERE w.conversation_id = @conversation AND w.created_at < LEAST(target.before, target.cap) AND w.state <> 'redone' AND w.origin = 'user'
            ORDER BY w.created_at DESC LIMIT 1
        ), files AS (
            SELECT id, created_at, synced_commit FROM (SELECT id, created_at, NULL::text AS synced_commit FROM recorded UNION ALL SELECT * FROM restored) point
            ORDER BY created_at DESC LIMIT 1
        )
        """;

    /// <summary>
    /// The checkpoint holding the files as they were when <paramref name="runId"/> started (edit and
    /// resend): the newest of the latest checkpoint recorded before that turn (a turn of this
    /// conversation ordered before it, the branch creation, or a subagent's or the user's own checkpoint
    /// (a sync or milestone without a run) recorded before it) and the checkpoint the latest earlier rewind that was not redone restored the files to.
    /// Read inside the caller's locked transaction.
    /// </summary>
    internal static async Task<Guid?> EditRestorePointAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            WITH target AS (SELECT created_at, id, created_at AS before, NULL::integer AS through, 'infinity'::timestamptz AS cap FROM runs
                WHERE id = @run AND conversation_id = @conversation),
            {FilesAtTargetSql}
            SELECT id FROM files;
            """, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("conversation", conversationId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
    }

    /// <summary>A checkpoint of any branch of the project (fork source), owner-scoped.</summary>
    internal async Task<CodingCheckpoint?> GetProjectCheckpointAsync(Guid ownerUserId, Guid projectId, Guid checkpointId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {CheckpointColumns} FROM coding_checkpoints k
            JOIN project_branches b ON b.conversation_id = k.conversation_id
            WHERE k.id = @id AND b.project_id = @project AND b.owner_user_id = @owner AND k.ref_deleted_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("id", checkpointId);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCheckpoint(reader, 0) : null;
    }

    /// <summary>The commit the conversation's git branch was at when a checkpoint was recorded: the newest turn commit, milestone or
    /// sync before it, or where a rewind since then left the branch. Null: the branch's start.</summary>
    internal async Task<string?> BranchTipAtAsync(Guid ownerUserId, CodingCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT tip FROM (
                SELECT commit_sha AS tip, created_at FROM coding_checkpoints
                WHERE conversation_id = @conversation AND kind <> 'snapshot' AND sequence < @sequence AND ref_deleted_at IS NULL
                UNION ALL
                SELECT reset_tip, created_at FROM coding_rewinds
                WHERE conversation_id = @conversation AND reset_tip IS NOT NULL AND state <> 'redone' AND created_at < @at) moved
            ORDER BY created_at DESC LIMIT 1;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", checkpoint.ConversationId);
        command.Parameters.AddWithValue("sequence", checkpoint.Sequence);
        command.Parameters.AddWithValue("at", checkpoint.CreatedAt);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>Whether the user synced the branch with its base (a <c>sync</c> checkpoint without a run: a rebase)
    /// after the checkpoint with <paramref name="sequence"/> was recorded.</summary>
    internal async Task<bool> UserSyncFollowsAsync(Guid ownerUserId, Guid conversationId, int sequence, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM coding_checkpoints
                WHERE conversation_id = @conversation AND run_id IS NULL AND kind = 'sync' AND sequence > @sequence);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("sequence", sequence);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<CodingCheckpoint?> LatestCheckpointAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var page = await ListCheckpointsAsync(ownerUserId, conversationId, 1, null, cancellationToken);
        return page.Count == 0 ? null : page[0];
    }

    /// <summary>The branch-creation checkpoint (null once retention removed it).</summary>
    internal async Task<CodingCheckpoint?> GetBaseCheckpointAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT {CheckpointColumns} FROM coding_checkpoints k
            WHERE k.conversation_id = @conversation AND k.kind = 'base' ORDER BY k.sequence LIMIT 1;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCheckpoint(reader, 0) : null;
    }

    /// <summary>Newest first; <paramref name="beforeSequence"/> pages backwards.</summary>
    internal async Task<IReadOnlyList<CodingCheckpoint>> ListCheckpointsAsync(Guid ownerUserId, Guid conversationId, int limit,
        int? beforeSequence, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {CheckpointColumns} FROM coding_checkpoints k
            WHERE k.conversation_id = @conversation AND (@before IS NULL OR k.sequence < @before)
            ORDER BY k.sequence DESC LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.Integer) { Value = (object?)beforeSequence ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var checkpoints = new List<CodingCheckpoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) checkpoints.Add(ReadCheckpoint(reader, 0));
        return checkpoints;
    }

    /// <summary>
    /// What /undo steps back to. The transcript's states are one checkpoint per run that is still visible: its turn
    /// commit or, for a run an applied rewind cut, the newest checkpoint of the part that rewind kept (runs a rewind
    /// hid have none: their checkpoint rows stay, but they are no longer part of the conversation). The target is
    /// the state before the current one: with an open files-and-conversation rewind the current state is its
    /// checkpoint (for one whose files went to the user's own sync or milestone, the state that checkpoint follows),
    /// otherwise the newest state. <c>Target</c> null: only the branch creation precedes the current
    /// state. <c>Any</c> false: no turn has a state at all. <c>Rewound</c>: a files-and-conversation rewind is open.
    /// <c>Files</c>: the user's own sync or milestone (a checkpoint without a run) that holds the files as they were
    /// when the undone turn started (<see cref="EditRestorePointAsync"/>), when that is one recorded after the
    /// target; the files and branch go there instead of to the target, so undoing a turn keeps what the user
    /// committed or rebased before it.
    /// </summary>
    internal async Task<(Guid? Target, bool Any, bool Rewound, Guid? Files)> FindUndoTargetAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        (int Sequence, Guid? Run)? pending;
        var states = new List<(int Sequence, Guid Id, Guid Run)>();
        await using (var command = new NpgsqlCommand("""
            SELECT k.sequence, k.run_id FROM coding_rewinds w JOIN coding_checkpoints k ON k.id = w.checkpoint_id
            WHERE w.conversation_id = @conversation AND w.state = 'pending';
            SELECT DISTINCT ON (r.id) k.sequence, k.id, r.id
            FROM coding_checkpoints k JOIN runs r ON r.id = k.run_id AND r.conversation_id = k.conversation_id
            WHERE k.conversation_id = @conversation AND k.ref_deleted_at IS NULL AND r.transcript_hidden_by IS NULL
              AND CASE WHEN r.visible_through_sequence IS NULL THEN k.kind = 'turn'
                  ELSE k.kind <> 'turn' AND k.run_sequence <= r.visible_through_sequence END
            ORDER BY r.id, k.sequence DESC;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            pending = await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)) : null;
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) states.Add((reader.GetInt32(0), reader.GetGuid(1), reader.GetGuid(2)));
        }
        states.Sort((left, right) => right.Sequence.CompareTo(left.Sequence));
        // With an open rewind the current state is its checkpoint, or the state its run-less checkpoint follows;
        // otherwise it is the newest state. The undone turn is the current state's.
        var reachable = pending is { } open ? states.Where(state => state.Sequence < open.Sequence).ToList() : states;
        var atState = pending is not { Run: not null };
        var earlier = atState ? reachable.Skip(1).ToList() : reachable;
        var undone = atState ? reachable.Count > 0 ? reachable[0].Run : (Guid?)null : pending!.Value.Run;
        Guid? target = earlier.Count > 0 ? earlier[0].Id : null;
        Guid? files = null;
        if (undone is { } run
            && await EditRestorePointAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, run, cancellationToken) is { } point)
        {
            await using var own = new NpgsqlCommand("""
                SELECT id FROM coding_checkpoints
                WHERE id = @point AND run_id IS NULL AND kind IN ('sync', 'milestone') AND ref_deleted_at IS NULL AND sequence > @after;
                """, ownerDb.Connection, ownerDb.Transaction);
            own.Parameters.AddWithValue("point", point);
            own.Parameters.AddWithValue("after", earlier.Count > 0 ? earlier[0].Sequence : 0);
            files = await own.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
        }
        return (target, states.Count > 0, pending is not null, files);
    }

    /// <summary>Branch-commit checkpoints at or before <paramref name="sequence"/>, newest first.</summary>
    internal async Task<IReadOnlyList<CodingCheckpoint>> BranchCheckpointsThroughAsync(Guid ownerUserId, Guid conversationId, int sequence,
        int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {CheckpointColumns} FROM coding_checkpoints k
            WHERE k.conversation_id = @conversation AND k.sequence <= @sequence AND k.kind <> 'snapshot'
            ORDER BY k.sequence DESC LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("limit", limit);
        var checkpoints = new List<CodingCheckpoint>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) checkpoints.Add(ReadCheckpoint(reader, 0));
        return checkpoints;
    }

    internal async Task<int> CountCheckpointsAsync(Guid ownerUserId, Guid conversationId, Guid runId, CodingCheckpointKind kind,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM coding_checkpoints WHERE conversation_id = @conversation AND run_id = @run AND kind = @kind;",
            connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("kind", CodingCheckpoint.KindName(kind));
        return checked((int)(long)(await command.ExecuteScalarAsync(cancellationToken))!);
    }

    /// <summary>The transcript position closing a tool call's group (a mid-run checkpoint's visible-through point).</summary>
    internal async Task<int?> ToolRunSequenceAsync(Guid ownerUserId, Guid executionId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        // The group's last result: a visible prefix must never split a tool group.
        await using var command = new NpgsqlCommand("""
            SELECT max(sibling.run_sequence) FROM tool_executions call
            JOIN tool_executions sibling ON sibling.run_id = call.run_id AND sibling.provider_turn_id = call.provider_turn_id
            WHERE call.id = @id;
            """, connection);
        command.Parameters.AddWithValue("id", executionId);
        return await command.ExecuteScalarAsync(cancellationToken) is int sequence ? sequence : null;
    }

    // Rewinds ------------------------------------------------------------------------------------

    /// <summary>
    /// Locks the conversation row (<c>FOR UPDATE</c>, the lock turn admission holds while it reads
    /// pending rewinds) and refuses while the conversation has active work. User rewinds, redo and
    /// edits claim the conversation under this lock (<see cref="ClaimGitOperationAsync"/>) and run their
    /// git work after it commits; admission refuses a claimed conversation, so a rewind is either visible
    /// to an admission or created after it, never applied half-way.
    /// </summary>
    internal static async Task LockIdleConversationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, string operation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT 1 FROM conversations WHERE id = @conversation AND owner_user_id = @owner FOR UPDATE;
            SELECT {ActiveWorkSql("@conversation")};
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException("Coding conversation was not found.");
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.GetBoolean(0))
            throw new CodingConflictException(
                $"Cannot {operation} while the conversation has an active or queued turn, a running background command, an open terminal or an unsettled subagent; stop (/stop all stops the subagents too), close or wait for them first.");
    }

    /// <summary>
    /// Why a files-and-conversation rewind to <paramref name="checkpoint"/> cannot be applied at the
    /// next admission, or null: its run must be a settled turn of this conversation that no earlier
    /// rewind hid, and a partial point must lie in the part an earlier rewind left visible.
    /// </summary>
    internal static async Task<string?> ConversationRewindRefusalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CodingCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        if (checkpoint.RunId is not { } run)
            return checkpoint.Kind == CodingCheckpointKind.Base
                ? "The branch-creation checkpoint has no turn to rewind the conversation to; rewind files only, or start a new conversation."
                : $"This {(checkpoint.Kind == CodingCheckpointKind.Sync ? "sync" : "milestone")} was made outside any turn, so only its files can be restored; rewind files only, or choose a turn's checkpoint.";
        await using var command = new NpgsqlCommand("""
            SELECT r.status, r.transcript_hidden_by IS NOT NULL, r.visible_through_sequence
            FROM runs r WHERE r.id = @run AND r.conversation_id = @conversation;
            """, connection, transaction);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return "This checkpoint was recorded during a subagent's work, which is not part of this transcript; rewind files only, or choose a checkpoint of this conversation's own turns.";
        if (reader.GetBoolean(1))
            return "This checkpoint belongs to messages an earlier rewind already hid; rewind files only, or choose a visible checkpoint.";
        var visible = checkpoint.Kind == CodingCheckpointKind.Turn ? null : checkpoint.RunSequence;
        if (!reader.IsDBNull(2) && (visible is null || visible > reader.GetInt32(2)))
            return "This checkpoint lies in the part of its turn an earlier rewind hid; rewind files only, or choose a visible checkpoint.";
        return null;
    }

    /// <summary>
    /// Records a completed file restore; older open rewinds of the conversation are superseded. A
    /// files-and-conversation rewind rewinds the transcript to the checkpoint's run, or, with
    /// <paramref name="editedRunId"/> (edit and resend), to just before that turn, which is hidden too, or, with
    /// <paramref name="transcript"/> (/undo over the user's own sync or milestone), to that checkpoint's run while
    /// the files went to <paramref name="checkpoint"/>.
    /// </summary>
    internal static async Task<CodingRewind> InsertRewindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CodingCheckpoint checkpoint, string scope,
        string origin, string safetyRef, string safetyCommit, string previousTip, string? resetTip, int restoredPaths,
        CancellationToken cancellationToken, Guid? editedRunId = null, CodingCheckpoint? transcript = null)
    {
        if (editedRunId is not null && scope != "files_and_conversation")
            throw new ArgumentException("An edited turn rewinds files and conversation.", nameof(editedRunId));
        if (transcript is not null && (scope != "files_and_conversation" || editedRunId is not null))
            throw new ArgumentException("A separate transcript target belongs to a files-and-conversation rewind without an edited turn.", nameof(transcript));
        var visibleAt = transcript ?? checkpoint;
        await using (var supersede = new NpgsqlCommand("""
            UPDATE coding_rewinds SET state = 'superseded', settled_at = clock_timestamp()
            WHERE conversation_id = @conversation AND state IN ('pending', 'restored');
            """, connection, transaction))
        {
            supersede.Parameters.AddWithValue("conversation", conversationId);
            await supersede.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var command = new NpgsqlCommand($"""
            INSERT INTO coding_rewinds AS w(id, conversation_id, checkpoint_id, scope, origin, target_run_id,
                visible_through_run_sequence, safety_ref, safety_commit, previous_tip, reset_tip, restored_paths, state, hides_target)
            VALUES (@id, @conversation, @checkpoint, @scope, @origin, @run, @visible, @safety_ref, @safety_commit,
                @previous, @reset, @paths, CASE WHEN @scope = 'files' THEN 'restored' ELSE 'pending' END, @hides_target)
            RETURNING {RewindColumns};
            """, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("checkpoint", checkpoint.Id);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("origin", origin);
        command.Parameters.Add(new NpgsqlParameter("run", NpgsqlDbType.Uuid)
        {
            Value = (object?)editedRunId ?? (object?)visibleAt.RunId ?? DBNull.Value
        });
        // A turn checkpoint keeps its whole run visible; a tool-group checkpoint keeps the
        // transcript through the group it follows (always a tool-group boundary).
        command.Parameters.Add(new NpgsqlParameter("visible", NpgsqlDbType.Integer)
        {
            Value = editedRunId is not null || visibleAt.Kind == CodingCheckpointKind.Turn
                ? DBNull.Value : (object?)visibleAt.RunSequence ?? DBNull.Value
        });
        command.Parameters.AddWithValue("hides_target", editedRunId is not null);
        command.Parameters.AddWithValue("safety_ref", safetyRef);
        command.Parameters.AddWithValue("safety_commit", safetyCommit);
        command.Parameters.AddWithValue("previous", previousTip);
        command.Parameters.Add(new NpgsqlParameter("reset", NpgsqlDbType.Text) { Value = (object?)resetTip ?? DBNull.Value });
        command.Parameters.AddWithValue("paths", restoredPaths);
        CodingRewind rewind;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            rewind = ReadRewind(reader, 0);
        }
        return rewind;
    }

    private const string OpenUserRewindSql = """
        w.conversation_id = @conversation AND w.origin = 'user' AND w.state IN ('pending', 'restored')
        AND NOT EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id = w.conversation_id AND r.created_at > w.created_at)
        """;

    // The user's own sync or milestone after the rewind moved the branch on from it: a redo would drop that commit (the
    // tip is no longer the one the rewind left), so it ends the redo as a turn does. A files-and-conversation rewind is
    // still applied at the next admission.
    private const string MovedOnSql = """
        EXISTS(SELECT 1 FROM coding_checkpoints moved WHERE moved.conversation_id = w.conversation_id AND moved.run_id IS NULL
            AND moved.kind IN ('sync', 'milestone') AND moved.created_at > w.created_at)
        """;

    private const string RedoableSql = $"{OpenUserRewindSql} AND NOT {MovedOnSql}";

    /// <summary>
    /// The newest user rewind that can still be redone: pending, or a files-only restore with no
    /// turn admitted since. Locked when read inside the caller's transaction.
    /// </summary>
    internal static async Task<CodingRewind?> RedoableRewindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {RewindColumns} FROM coding_rewinds w WHERE {RedoableSql}
            ORDER BY w.created_at DESC LIMIT 1
            FOR UPDATE OF w;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRewind(reader, 0) : null;
    }

    /// <summary>The rewind the banner names now, read in its own scope (for a command's reply).</summary>
    internal async Task<CodingPendingRewind?> PendingRewindAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
        return await PendingRewindAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, cancellationToken);
    }

    /// <summary>
    /// For the API and the conversation state stream, what the pending-rewind banner names: the redoable user rewind (as
    /// <see cref="RedoableRewindAsync"/>) with its checkpoint's sequence, or else a files-and-conversation rewind still
    /// waiting for the next admission after the user's sync or milestone ended its redo (not redoable).
    /// </summary>
    internal static async Task<CodingPendingRewind?> PendingRewindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT w.id, w.scope, w.checkpoint_id, k.sequence, w.restored_paths, w.created_at, NOT {MovedOnSql}
            FROM coding_rewinds w JOIN coding_checkpoints k ON k.id = w.checkpoint_id
            WHERE {OpenUserRewindSql} AND (w.state = 'pending' OR NOT {MovedOnSql})
            ORDER BY w.created_at DESC LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetDateTime(5),
                reader.GetBoolean(6))
            : null;
    }

    /// <summary>
    /// The newest pending <c>ask_user</c> question with intent <c>request_build_mode</c> of a coding
    /// conversation in Plan mode (its tool execution ID), or null. The executed arguments are
    /// re-parsed like every question projection, so an unparsable row never claims the intent.
    /// </summary>
    internal static async Task<Guid?> BuildRequestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT te.id, te.provider_arguments_json
            FROM pending_user_questions q
            JOIN tool_executions te ON te.id = q.tool_execution_id
            JOIN coding_conversations cc ON cc.conversation_id = q.conversation_id AND cc.mode = 'plan'
            WHERE q.conversation_id = @conversation AND te.provider_tool_name = 'ask_user' AND te.status = 'succeeded'
                AND te.provider_arguments_json IS NOT NULL
            ORDER BY q.created_at DESC, q.tool_execution_id DESC;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (AskUserTool.TryParseArguments(reader.GetString(1), out var arguments, out _)
                && arguments!.Intent == AskUserTool.RequestBuildModeIntent)
                return reader.GetGuid(0);
        return null;
    }

    /// <summary>
    /// Marks the rewind redone and re-opens the user's rewind it had superseded, if any: the files are back at that
    /// earlier rewind's checkpoint (the redone one's safety point), so its transcript part must be in effect again,
    /// and a further redo returns it too (rewinds redo as a stack, newest first). The superseded rewind is the newest
    /// earlier one that was not itself redone (a rewind is superseded only by a later one's insert; a redone one in
    /// between is a step already returned, so after undo, undo, redo, undo, redo the first undo is open again). A
    /// pending rewind is never left superseded across a turn: admission applies it. A files-only one may be, and
    /// re-opening it is harmless (it is no longer redoable once a turn followed it).
    /// </summary>
    internal static async Task<bool> MarkRedoneAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewindId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH redone AS (
                UPDATE coding_rewinds SET state = 'redone', settled_at = clock_timestamp()
                WHERE id = @id AND state IN ('pending', 'restored')
                RETURNING conversation_id, created_at
            ), reopened AS (
                UPDATE coding_rewinds w
                SET state = CASE WHEN w.scope = 'files' THEN 'restored' ELSE 'pending' END, settled_at = NULL
                FROM redone
                WHERE w.id = (SELECT earlier.id FROM coding_rewinds earlier
                              WHERE earlier.conversation_id = redone.conversation_id AND earlier.created_at < redone.created_at
                                AND earlier.state <> 'redone'
                              ORDER BY earlier.created_at DESC LIMIT 1)
                  AND w.state = 'superseded' AND w.origin = 'user'
            )
            SELECT count(*) FROM redone;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", rewindId);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))! == 1;
    }

    /// <summary>
    /// True while the conversation, or for a subagent's the root conversation of its team, has a pending
    /// files-and-conversation rewind or a git operation: autonomous turns (wakes, cron occurrences) are held until the next
    /// user turn applies the rewind or a redo cancels it. A subagent woken meanwhile would write into the rewound worktree
    /// (redo then refuses), for a parent whose turn may be among the rewound ones.
    /// </summary>
    internal static string PendingRewindSql(string conversation)
    {
        var held = $"ANY(ARRAY[{conversation}, (SELECT team.team_conversation_id FROM team_members team WHERE team.conversation_id = {conversation})])";
        return $"(EXISTS(SELECT 1 FROM coding_rewinds pending_rewind WHERE pending_rewind.conversation_id = {held} AND pending_rewind.state = 'pending')"
            + $" OR EXISTS(SELECT 1 FROM coding_conversations git_claim WHERE git_claim.conversation_id = {held} AND git_claim.git_operation_id IS NOT NULL))";
    }

    // IPendingConversationRewindSource: a rewind or redo is moving this conversation's files.
    public async Task<bool> HoldsGitOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM coding_conversations WHERE conversation_id = @conversation AND git_operation_id IS NOT NULL);",
            connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Under the caller's conversation lock, after its idle check: claims the conversation for git work
    /// that runs after this transaction commits. Turn admission refuses a claimed conversation as busy,
    /// autonomous turns are held, and rewinds, redo and worktree maintenance see it as active work, so
    /// the conversation stays as the idle check found it until the claim settles.
    /// </summary>
    internal static async Task<Guid> ClaimGitOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var claim = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations SET git_operation_id = @claim
            WHERE conversation_id = @conversation AND owner_user_id = @owner AND git_operation_id IS NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("claim", claim);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new CodingConflictException("Another rewind of this conversation is in progress; retry when it finishes.");
        return claim;
    }

    /// <summary>Ends a claim inside the transaction that records its outcome. False when it is no longer held.</summary>
    internal static async Task<bool> SettleGitOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, Guid claim, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations SET git_operation_id = NULL WHERE conversation_id = @conversation AND git_operation_id = @claim;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("claim", claim);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Releases a claim whose work changed nothing or was put back. Not cancellable: it must not stay held.</summary>
    internal async Task ReleaseGitOperationAsync(Guid ownerUserId, Guid conversationId, Guid claim)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, CancellationToken.None);
        await SettleGitOperationAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, claim, CancellationToken.None);
    }

    /// <summary>
    /// After a restart nothing works on the owner's trees, so marks a crash left can be settled: claims
    /// are released and a worktree being cleaned is usable again (its content is rebuildable). Rows left
    /// mid-removal, mid-rename or mid-deletion are left for the maintenance pass to finish.
    /// </summary>
    internal async Task ReleaseInterruptedClaimsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations SET git_operation_id = NULL WHERE owner_user_id = @owner AND git_operation_id IS NOT NULL;
            UPDATE project_branches SET worktree_state = 'present' WHERE owner_user_id = @owner AND worktree_state = 'reclaiming';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Worktree claims --------------------------------------------------------------------------------

    /// <summary>
    /// Under the conversation row lock that turn and terminal admission take, checks the worktree idle and
    /// marks it <paramref name="state"/> (<c>removing</c>, <c>reclaiming</c>) before the lock is released.
    /// A turn admitted afterwards stops at <see cref="CodingService.EnsureWorktreeAsync"/> and a terminal
    /// at its state check, so the git work that follows cannot run under either. False when not idle.
    /// </summary>
    internal async Task<bool> ClaimWorktreeAsync(Guid ownerUserId, Guid conversationId, string state, string eligibleSql,
        Action<NpgsqlCommand> bind, Func<bool> isSettling, CancellationToken cancellationToken)
    {
        await using var ownerDb = await BeginAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var idle = new NpgsqlCommand($"""
            SELECT 1 FROM conversations WHERE id = @conversation AND owner_user_id = @owner FOR UPDATE;
            SELECT ({eligibleSql}) AND NOT ({ActiveWorkSql("@conversation")});
            """, connection, transaction))
        {
            idle.Parameters.AddWithValue("conversation", conversationId);
            idle.Parameters.AddWithValue("owner", ownerUserId);
            bind(idle);
            await using var reader = await idle.ExecuteReaderAsync(cancellationToken);
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.GetBoolean(0) || isSettling()) return false;
        }
        await using (var mark = new NpgsqlCommand(
            "UPDATE project_branches SET worktree_state = @state WHERE conversation_id = @conversation AND owner_user_id = @owner;",
            connection, transaction))
        {
            mark.Parameters.AddWithValue("state", state);
            mark.Parameters.AddWithValue("conversation", conversationId);
            mark.Parameters.AddWithValue("owner", ownerUserId);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>Ends a cleaning claim; <paramref name="reclaimedAt"/> is null when the clean failed.</summary>
    internal async Task SettleReclaimAsync(Guid ownerUserId, Guid conversationId, DateTime? reclaimedAt, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE project_branches SET worktree_state = 'present',
                dependencies_reclaimed_at = COALESCE(@now, dependencies_reclaimed_at)
            WHERE conversation_id = @conversation AND owner_user_id = @owner AND worktree_state = 'reclaiming';
            """, ownerDb.Connection);
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = (object?)reclaimedAt ?? DBNull.Value });
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Default-branch rename claims ----------------------------------------------------------------------

    /// <summary>Records the rename's outcome: the row names <paramref name="newName"/> when it took effect. False without the mark.</summary>
    internal async Task<bool> SettleDefaultBranchRenameAsync(Guid ownerUserId, Guid projectId, string? newName, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE projects SET renaming_default_branch = NULL,
                default_branch = COALESCE(@name, default_branch),
                revision = revision + CASE WHEN @name IS NULL THEN 0 ELSE 1 END,
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner AND renaming_default_branch IS NOT NULL;
            """, ownerDb.Connection);
        command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = (object?)newName ?? DBNull.Value });
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // IPendingConversationRewindSource
    public async Task<PendingConversationRewind?> FindPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, target_run_id, visible_through_run_sequence, hides_target FROM coding_rewinds
            WHERE conversation_id = @conversation AND state = 'pending'
            ORDER BY created_at DESC LIMIT 1
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetBoolean(3));
    }

    public async Task MarkAppliedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid rewindId,
        Guid appliedRunId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE coding_rewinds SET state = 'applied', applied_run_id = @run, settled_at = clock_timestamp()
            WHERE id = @id AND state = 'pending';
            """, connection, transaction);
        command.Parameters.AddWithValue("id", rewindId);
        command.Parameters.AddWithValue("run", appliedRunId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The conversation rewind is no longer pending; the turn was not admitted with its mask.");
    }

    // Diagnostics --------------------------------------------------------------------------------

    /// <summary>Records (or refreshes the open occurrence of) one diagnostic. Never throws for duplicates.</summary>
    internal async Task RecordDiagnosticAsync(Guid ownerUserId, Guid projectId, Guid? conversationId, Guid? runId,
        string kind, string code, string message, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO coding_diagnostics(id, owner_user_id, project_id, conversation_id, run_id, kind, code, message)
            SELECT @id, @owner, @project, @conversation, @run, @kind, @code, @message
            WHERE EXISTS(SELECT 1 FROM projects WHERE id = @project)
              AND (@conversation IS NULL OR EXISTS(SELECT 1 FROM project_branches WHERE conversation_id = @conversation))
            ON CONFLICT (project_id, conversation_id, kind, code) WHERE resolved_at IS NULL DO UPDATE
                SET message = EXCLUDED.message, run_id = EXCLUDED.run_id, last_seen_at = clock_timestamp(),
                    occurrences = coding_diagnostics.occurrences + 1;
            """, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.Add(new NpgsqlParameter("conversation", NpgsqlDbType.Uuid) { Value = (object?)conversationId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("run", NpgsqlDbType.Uuid) { Value = (object?)runId ?? DBNull.Value });
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("message", TextBounds.BoundDiagnostic(message, CodingSchema.MaximumDiagnosticMessageLength));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Resolves open diagnostics of these kinds (and, when given, only these codes).</summary>
    internal async Task ResolveDiagnosticsAsync(Guid ownerUserId, Guid projectId, Guid? conversationId, IReadOnlyList<string> kinds,
        IReadOnlyList<string>? exceptCodes, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE coding_diagnostics SET resolved_at = clock_timestamp()
            WHERE project_id = @project AND owner_user_id = @owner AND conversation_id IS NOT DISTINCT FROM @conversation
              AND kind = ANY(@kinds) AND resolved_at IS NULL AND NOT code = ANY(@except);
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add(new NpgsqlParameter("conversation", NpgsqlDbType.Uuid) { Value = (object?)conversationId ?? DBNull.Value });
        command.Parameters.AddWithValue("kinds", kinds.ToArray());
        command.Parameters.AddWithValue("except", (exceptCodes ?? []).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<IReadOnlyList<CodingDiagnostic>> ListOpenDiagnosticsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid projectId, Guid? conversationId, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, project_id, conversation_id, run_id, kind, code, message, occurrences, created_at, last_seen_at
            FROM coding_diagnostics
            WHERE project_id = @project AND resolved_at IS NULL
              AND (conversation_id IS NULL OR conversation_id IS NOT DISTINCT FROM @conversation)
            ORDER BY last_seen_at DESC, id LIMIT @limit;
            """, connection, transaction);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.Add(new NpgsqlParameter("conversation", NpgsqlDbType.Uuid) { Value = (object?)conversationId ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        var diagnostics = new List<CodingDiagnostic>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            diagnostics.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetInt32(7), reader.GetDateTime(8), reader.GetDateTime(9)));
        return diagnostics;
    }

    internal async Task<IReadOnlyList<CodingDiagnostic>> ListOpenDiagnosticsAsync(Guid ownerUserId, Guid projectId, Guid? conversationId,
        int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        return await ListOpenDiagnosticsAsync(connection, ownerDb.Transaction, projectId, conversationId, limit, cancellationToken);
    }

    // Readers ------------------------------------------------------------------------------------

    private static void AddLanguage(NpgsqlCommand command, ProjectLanguageSettings? language)
    {
        command.Parameters.AddWithValue("set_language", language is not null);
        command.Parameters.Add(new NpgsqlParameter("language_packs", NpgsqlDbType.Array | NpgsqlDbType.Text)
        { Value = (object?)language?.Packs?.ToArray() ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("format_on_edit", NpgsqlDbType.Boolean)
        { Value = (object?)language?.FormatOnEdit ?? DBNull.Value });
    }

    /// <summary>Sets a project's language settings during creation (no revision change).</summary>
    internal async Task SetLanguageSettingsAsync(Guid ownerUserId, Guid projectId, ProjectLanguageSettings language, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "UPDATE projects SET language_packs = @language_packs, format_on_edit = @format_on_edit WHERE id = @id AND owner_user_id = @owner AND @set_language;",
            connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        AddLanguage(command, language);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The language settings of a project, or null when it does not exist.</summary>
    internal async Task<ProjectLanguageSettings?> GetLanguageSettingsAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("SELECT language_packs, format_on_edit FROM projects WHERE id = @id AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ProjectLanguageSettings(reader.IsDBNull(0) ? null : reader.GetFieldValue<string[]>(0),
                reader.IsDBNull(1) ? null : reader.GetBoolean(1))
            : null;
    }

    private static CodingProject ReadProject(NpgsqlDataReader reader, int offset) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetString(offset + 2), reader.GetString(offset + 3),
        reader.IsDBNull(offset + 4) ? null : reader.GetGuid(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetGuid(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
        reader.GetString(offset + 7), reader.GetString(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetString(offset + 9),
        reader.GetInt64(offset + 10), reader.GetInt64(offset + 11), reader.GetDateTime(offset + 12),
        reader.GetDateTime(offset + 13),
        reader.IsDBNull(offset + 14) ? null
            : JsonSerializer.Deserialize<Harness.Storage.RemoteStorageSettings>(reader.GetString(offset + 14), StorageJson),
        reader.IsDBNull(offset + 15) ? null
            : JsonSerializer.Deserialize<Harness.Storage.GitCompatibilityReport>(reader.GetString(offset + 15), StorageJson),
        new ProjectLanguageSettings(reader.IsDBNull(offset + 16) ? null : reader.GetFieldValue<string[]>(offset + 16),
            reader.IsDBNull(offset + 17) ? null : reader.GetBoolean(offset + 17)));

    internal static readonly JsonSerializerOptions StorageJson = new(JsonSerializerDefaults.Web);

    private static CodingBranch ReadBranch(NpgsqlDataReader reader, int offset) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetGuid(offset + 2), reader.GetGuid(offset + 3),
        reader.GetString(offset + 4), reader.GetString(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetGuid(offset + 6),
        reader.GetString(offset + 7), reader.GetString(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetString(offset + 9),
        reader.GetDateTime(offset + 10), reader.GetDateTime(offset + 11), reader.GetBoolean(offset + 12),
        CodingModes.Parse(reader.GetString(offset + 13)), reader.GetInt64(offset + 14),
        reader.IsDBNull(offset + 15) ? null : reader.GetString(offset + 15), reader.GetString(offset + 16),
        reader.IsDBNull(offset + 17) ? null : reader.GetString(offset + 17),
        reader.IsDBNull(offset + 18) ? null : reader.GetString(offset + 18),
        reader.IsDBNull(offset + 19) ? null : reader.GetGuid(offset + 19),
        reader.IsDBNull(offset + 20) ? null : reader.GetString(offset + 20));

    internal static CodingCheckpoint ReadCheckpoint(NpgsqlDataReader reader, int offset) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetInt32(offset + 2),
        CodingCheckpoint.ParseKind(reader.GetString(offset + 3)),
        reader.IsDBNull(offset + 4) ? null : reader.GetGuid(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetInt32(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
        reader.GetString(offset + 7), reader.GetString(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetString(offset + 9),
        reader.GetInt32(offset + 10), reader.GetInt32(offset + 11), reader.GetInt32(offset + 12),
        JsonSerializer.Deserialize<string[]>(reader.GetString(offset + 13)) ?? [],
        reader.GetDateTime(offset + 14), reader.GetBoolean(offset + 15),
        reader.IsDBNull(offset + 16) ? null : reader.GetGuid(offset + 16));

    private static CodingRewind ReadRewind(NpgsqlDataReader reader, int offset) => new(
        reader.GetGuid(offset), reader.GetGuid(offset + 1), reader.GetGuid(offset + 2), reader.GetString(offset + 3),
        reader.GetString(offset + 4), reader.IsDBNull(offset + 5) ? null : reader.GetGuid(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetInt32(offset + 6), reader.GetString(offset + 7),
        reader.GetString(offset + 8), reader.GetString(offset + 9),
        reader.IsDBNull(offset + 10) ? null : reader.GetString(offset + 10), reader.GetInt32(offset + 11),
        reader.GetString(offset + 12), reader.GetDateTime(offset + 13));
}
