using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Schema 14: isolated worktree members (docs/design/subagents.md#isolated-worktree-members).
/// An isolated member is a coding conversation of its own: its <c>project_branches</c> row names the coding conversation it
/// was forked from (<c>source_conversation_id</c>), whose branch is its base, its sync source and its merge target. A merge
/// into the source is a squash (<c>coding_conversations.sync_operation = 'squash'</c>) whose three-way base is the member's
/// last merged state (<c>squashed_commit</c>), so a later merge brings only new changes. <c>unmerged</c> holds the member's
/// work not contained in the source branch, recorded when its activation settles and after each merge; reminders
/// (<c>reminded_at</c>) and retirement (park or delete the branch) read it. Harness notices to an agent (reminders, a parked
/// branch) are <c>team_notices</c> rows delivered through <c>conversation_wakes</c> kind <c>team_notice</c>.
/// </summary>
internal static class SubagentWorktreeSchema
{
    internal static readonly string Sql = $$"""
        ALTER TABLE project_branches DROP CONSTRAINT IF EXISTS project_branches_branch_name_check;
        ALTER TABLE project_branches ADD CONSTRAINT project_branches_branch_name_check CHECK (
            branch_name ~ '^harness/[a-z0-9][a-z0-9-]{0,62}$'
            OR branch_name ~ '^harness/sub/[a-z0-9][a-z0-9-]{0,62}/[a-z][a-z0-9-]{0,22}[0-9]$');
        ALTER TABLE project_branches DROP CONSTRAINT IF EXISTS project_branches_status_check;
        ALTER TABLE project_branches ADD CONSTRAINT project_branches_status_check
            CHECK (status IN ('active', 'abandoned', 'merged', 'parked'));
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS source_conversation_id uuid;
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS squashed_commit text
            CHECK (squashed_commit IS NULL OR squashed_commit ~ '{{CodingSchema.ShaPattern}}');
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS unmerged jsonb
            CHECK (unmerged IS NULL OR jsonb_typeof(unmerged) = 'object');
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS reminded_at timestamptz;
        ALTER TABLE project_branches ADD COLUMN IF NOT EXISTS discarded_at timestamptz;
        DO $member_branches$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'project_branches'::regclass
                AND conname = 'project_branches_source_fk') THEN
                ALTER TABLE project_branches ADD CONSTRAINT project_branches_source_fk
                    FOREIGN KEY (source_conversation_id, owner_user_id) REFERENCES project_branches(conversation_id, owner_user_id)
                    ON DELETE CASCADE;
                ALTER TABLE project_branches ADD CONSTRAINT project_branches_member_check CHECK (
                    (source_conversation_id IS NULL) = (branch_name !~ '^harness/sub/')
                    AND (status <> 'parked' OR source_conversation_id IS NOT NULL)
                    AND (source_conversation_id IS NOT NULL OR (squashed_commit IS NULL AND unmerged IS NULL
                        AND reminded_at IS NULL AND discarded_at IS NULL)));
            END IF;
        END $member_branches$;
        CREATE INDEX IF NOT EXISTS project_branches_source_idx ON project_branches(source_conversation_id)
            WHERE source_conversation_id IS NOT NULL;

        ALTER TABLE coding_conversations DROP CONSTRAINT IF EXISTS coding_conversations_sync_operation_check;
        ALTER TABLE coding_conversations ADD CONSTRAINT coding_conversations_sync_operation_check
            CHECK (sync_operation IS NULL OR sync_operation IN ('rebase', 'merge', 'squash'));
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS sync_source_conversation_id uuid;
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS sync_source_commit text
            CHECK (sync_source_commit IS NULL OR sync_source_commit ~ '{{CodingSchema.ShaPattern}}');
        DO $squash_state$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid = 'coding_conversations'::regclass
                AND conname = 'coding_conversations_sync_source_check') THEN
                ALTER TABLE coding_conversations ADD CONSTRAINT coding_conversations_sync_source_check CHECK (
                    (sync_operation IS NOT DISTINCT FROM 'squash') = (sync_source_conversation_id IS NOT NULL)
                    AND (sync_source_commit IS NULL OR sync_source_conversation_id IS NOT NULL));
            END IF;
        END $squash_state$;
        CREATE INDEX IF NOT EXISTS coding_conversations_sync_source_idx ON coding_conversations(sync_source_conversation_id)
            WHERE sync_source_conversation_id IS NOT NULL;

        -- A Harness notice to an agent: its wake's authority (a rewind of that run's scope revokes it) and whether it wakes an
        -- idle agent (a reminder) or waits for its next delivery (a parked branch).
        CREATE TABLE IF NOT EXISTS team_notices (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            authority_run_id uuid NOT NULL REFERENCES runs (id) ON DELETE CASCADE,
            wake boolean NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS team_notices_conversation_idx ON team_notices (conversation_id);
        CREATE INDEX IF NOT EXISTS team_notices_authority_idx ON team_notices (authority_run_id);
        """;
}

/// <summary>
/// The team side of isolated worktree members (docs/design/subagents.md#isolated-worktree-members): what SubagentStore
/// adds for them (branch names, the report line, retirement deferral and disposition) and the expiry reminders. Database
/// only; the git side is <see cref="CodingService"/>'s (CodingSubagentBranches.cs).
/// </summary>
internal static class SubagentWorktrees
{
    internal const string Shared = "shared", Worktree = "worktree";
    internal const string SquashRefPrefix = "refs/harness/squash/";
    // Reminders at these fractions of the retirement setting: 30, 45 and 55 minutes of a 60-minute setting (plan section 6).
    internal static readonly double[] ReminderFractions = [0.5, 0.75, 11.0 / 12.0];
    // Members whose next mark falls within this fraction of the setting of a due one share its reminder (5 minutes of 60).
    internal const double CoalesceFraction = 1.0 / 12.0;
    internal const int MaximumReminderLines = 10;

    internal static string SquashRef(Guid memberConversationId) => SquashRefPrefix + memberConversationId.ToString("D");

    /// <summary>
    /// <c>harness/sub/&lt;stem&gt;/&lt;handle&gt;</c>, the stem being the team root's branch name without <c>harness/</c>
    /// (the plan's <c>harness/sub/&lt;parent-branch&gt;/&lt;handle&gt;</c> at depth 1). A nested member's source is a member
    /// branch, whose name would be a ref directory of its own; the root stem plus the team-unique handle stays unique.
    /// </summary>
    internal static string MemberBranchName(string sourceBranch, string handle)
    {
        var stem = sourceBranch.StartsWith("harness/sub/", StringComparison.Ordinal)
            ? sourceBranch["harness/sub/".Length..].Split('/')[0]
            : sourceBranch["harness/".Length..];
        return $"harness/sub/{stem}/{handle}";
    }

    internal sealed record Unmerged(int Commits, int Files, int Insertions, int Deletions)
    {
        internal string Describe() => string.Create(CultureInfo.InvariantCulture,
            $"{Commits} commit{(Commits == 1 ? "" : "s")}, {Files} file{(Files == 1 ? "" : "s")} +{Insertions} -{Deletions}");

        internal string Json() => JsonSerializer.Serialize(new { commits = Commits, files = Files, insertions = Insertions, deletions = Deletions });

        internal static Unmerged? Parse(string? json)
        {
            if (json is null) return null;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return new(root.GetProperty("commits").GetInt32(), root.GetProperty("files").GetInt32(),
                root.GetProperty("insertions").GetInt32(), root.GetProperty("deletions").GetInt32());
        }
    }

    // A parent's squash merge from the member is in progress: its retirement waits (plan section 2).
    internal static string MergingSql(string member) => $"""
        EXISTS (SELECT 1 FROM coding_conversations merging WHERE merging.sync_source_conversation_id={member}.conversation_id)
        """;

    // The member's branch row, as alias `member_branch` (LEFT JOIN ... ON TRUE).
    internal static string BranchJoinSql(string member) => $"""
        LEFT JOIN project_branches member_branch ON member_branch.conversation_id={member}.conversation_id
            AND member_branch.owner_user_id={member}.owner_user_id AND member_branch.source_conversation_id IS NOT NULL
        """;

    /// <summary>The report line of an isolated member's activation, or "" (plan section 6: branch, commits ahead, diff stat).</summary>
    internal static string ReportLine(string handle, string? branch, string? unmergedJson) => branch is null ? ""
        : Unmerged.Parse(unmergedJson) is { } unmerged
            ? $"Branch: {branch}, not merged: {unmerged.Describe()}. Review with git_inspect diff ref: {handle}; merge with git_sync start source: {handle}.\n"
            : $"Branch: {branch}, nothing to merge.\n";

    // ---- Retirement ----

    /// <summary>
    /// The parent's subagent.retire on an isolated member: null when it may retire (nothing unmerged, or the parent chose
    /// <paramref name="discard"/>, which is recorded), else the refusal (plan section 4: never discard work by accident).
    /// </summary>
    internal static async Task<string?> RetireRefusalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid member,
        bool discard, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT b.unmerged::text,m.handle FROM team_members m JOIN project_branches b ON b.conversation_id=m.conversation_id
                AND b.owner_user_id=m.owner_user_id AND b.source_conversation_id IS NOT NULL
            WHERE m.id=@member AND b.status='active';
            UPDATE project_branches b SET discarded_at=clock_timestamp() FROM team_members m
            WHERE @discard AND m.id=@member AND b.conversation_id=m.conversation_id AND b.owner_user_id=m.owner_user_id
              AND b.source_conversation_id IS NOT NULL AND b.status='active';
            """, connection, transaction);
        command.Parameters.AddWithValue("member", member);
        command.Parameters.AddWithValue("discard", discard);
        string? unmerged = null, handle = null;
        await using (var reader = await command.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token) && !reader.IsDBNull(0)) (unmerged, handle) = (reader.GetString(0), reader.GetString(1));
        if (discard || Unmerged.Parse(unmerged) is not { } work) return null;
        return $"not retired: {handle}'s unmerged work ({work.Describe()}). Merge it (git_inspect diff ref: {handle}, then git_sync start source: {handle}), "
               + $"resume it with subagent send, or retire with discard_unmerged: true to delete it.";
    }

    /// <summary>
    /// After a member retired in this transaction: an isolated member's branch is parked (unmerged work, not discarded) or
    /// abandoned (merged, empty or discarded), and the project's branch maintenance is due now, which removes the worktree
    /// directory and, for an abandoned branch, archives and deletes the branch (CodingMaintenance.ReconcileAsync). A parked
    /// branch is announced to the parent once, at its next delivery, without waking it. No-op for a shared member.
    /// </summary>
    internal static async Task SettleRetiredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid member,
        CancellationToken token)
    {
        string? handle = null, branch = null;
        Guid parent = Guid.Empty, owner = Guid.Empty;
        await using (var command = new NpgsqlCommand("""
            WITH settled AS (
                UPDATE project_branches b SET status=CASE WHEN b.discarded_at IS NULL AND b.unmerged IS NOT NULL THEN 'parked' ELSE 'abandoned' END,
                    status_changed_at=clock_timestamp(), reminded_at=NULL
                FROM team_members m
                WHERE m.id=@member AND b.conversation_id=m.conversation_id AND b.owner_user_id=m.owner_user_id
                  AND b.source_conversation_id IS NOT NULL AND b.status='active'
                RETURNING b.project_id,b.status,b.branch_name,m.handle,m.parent_conversation_id,m.owner_user_id),
            scheduled AS (
                UPDATE coding_maintenance due SET due_at=LEAST(due.due_at,clock_timestamp())
                FROM settled WHERE due.project_id=settled.project_id AND due.task='reconcile' RETURNING 1)
            SELECT handle,branch_name,parent_conversation_id,owner_user_id,(SELECT count(*) FROM scheduled)
            FROM settled WHERE status='parked';
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("member", member);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                (handle, branch, parent, owner) = (reader.GetString(0), reader.GetString(1), reader.GetGuid(2), reader.GetGuid(3));
        }
        if (handle is null) return;
        await NotifyAsync(connection, transaction, owner, parent, [member], wake: false,
            $"[Harness worktree notice] {handle} retired with unmerged work. Its branch {branch} is parked for the user " +
            $"(Coding inspector: inspect, merge or delete). You can still merge it with git_sync start source: {handle}.", token);
    }

    // ---- Notices ----

    /// <summary>
    /// A Harness notice to <paramref name="recipient"/> about <paramref name="members"/> (its children): one wake whose
    /// authority is the newest parent-side run that authorized one of their activations, in that run's scope and channel
    /// origin, as their reports are. Without such a run (none ever ran) nothing is sent. False when nothing was sent.
    /// </summary>
    internal static async Task<bool> NotifyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid recipient, IReadOnlyList<Guid> members, bool wake, string content, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH authority AS (
                SELECT r.id,r.execution_scope_id,r.channel_origin_event_id FROM subagent_tasks t JOIN runs r ON r.id=t.parent_run_id
                WHERE t.member_id=ANY(@members) AND t.owner_user_id=@owner AND r.conversation_id=@recipient
                ORDER BY r.created_at DESC,r.id DESC LIMIT 1),
            notice AS (
                INSERT INTO team_notices(id,owner_user_id,conversation_id,authority_run_id,wake)
                SELECT @notice,@owner,@recipient,id,@wake FROM authority RETURNING id)
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at,channel_origin_event_id)
            SELECT gen_random_uuid(),@owner,@recipient,authority.execution_scope_id,'team_notice',notice.id,@content,clock_timestamp(),
                authority.channel_origin_event_id
            FROM notice CROSS JOIN authority;
            """, connection, transaction);
        command.Parameters.AddWithValue("members", members.ToArray());
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("recipient", recipient);
        command.Parameters.AddWithValue("notice", Guid.NewGuid());
        command.Parameters.AddWithValue("wake", wake);
        command.Parameters.AddWithValue("content", TextBounds.Truncate(content.Trim(), ConversationWakeStore.MaximumContentCharacters));
        // The count is the outer statement's: the wake, inserted only with its notice.
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    // ---- Expiry reminders ----

    // ParentHeld: the parent is in Plan mode (its own, or that of a coding conversation above it), where git_sync is refused, or
    // a person stopped it and nobody wrote to it since (ConversationStop).
    private sealed record ReminderCandidate(Guid Member, string Handle, Guid Parent, string Branch, Unmerged Work, DateTime Activity,
        DateTime NextMark, bool ParentHeld);

    /// <summary>
    /// Sends the due expiry reminders of one owner (plan section 6) and returns the time until the next one (null: none).
    /// Only isolated members with unmerged work that are idle and not yet retiring are reminded, at 50%, 75% and 11/12
    /// of the retirement setting after their last activity; every member of the same parent whose next mark falls within
    /// 1/12 of the setting of a due one shares its reminder. The reminder wakes an idle parent, reaches a running one at its
    /// next boundary, and is held while the parent waits in team wait (ConversationWakeStore.AutonomousWakeSql: the report or
    /// timeout that ends the wait delivers it with them). No reminder is sent while the parent is in Plan mode, where it
    /// cannot merge, or stopped by the user; the latest mark passed meanwhile is sent when it is back in Build mode or works again.
    /// </summary>
    internal static async Task<(bool Sent, TimeSpan? Next)> RemindDueAsync(string connectionString, Guid owner, CancellationToken token)
    {
        TimeSpan retirement;
        List<(ReminderCandidate Candidate, Guid Team)> candidates;
        DateTime now;
        // Read without locks; each family with a due mark is decided again under its team lock (the lock order every team
        // writer follows: the team lock, then rows; SubagentStore.LockTeamAsync).
        await using (var read = await OwnerDb.ScopeAsync(connectionString, owner, token))
        {
            var settings = await SubagentSettings.ReadAsync(read.Connection, read.Transaction, token);
            retirement = TimeSpan.FromMinutes(settings.RetirementMinutes);
            (candidates, now) = await CandidatesAsync(read.Connection, read.Transaction, owner, null, retirement, token, lockRows: false);
        }
        var window = retirement * CoalesceFraction;
        DateTime? soonest = null;
        var sent = false;
        foreach (var family in candidates.GroupBy(item => (item.Candidate.Parent, item.Team)))
        {
            var unlocked = family.Select(item => item.Candidate).ToList();
            if (!unlocked.Any(candidate => candidate.NextMark <= now))
            {
                foreach (var candidate in unlocked) if (soonest is null || candidate.NextMark < soonest) soonest = candidate.NextMark;
                continue;
            }
            await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
            var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
            await SubagentStore.LockTeamAsync(connection, transaction, family.Key.Team, token);
            var (locked, at) = await CandidatesAsync(connection, transaction, owner, family.Key.Parent, retirement, token, lockRows: true);
            var members = locked.Select(item => item.Candidate).ToList();
            // A parent in Plan mode cannot merge (git_sync is refused there): a reminder would wake it, up to three times
            // per member, for nothing it can do. The marks are held; the latest one passed is sent once it is in Build
            // mode again, and at retirement the branch is parked for the user as always. The same for a stopped parent.
            var held = members.Any(candidate => candidate.ParentHeld);
            var included = !held && members.Any(candidate => candidate.NextMark <= at)
                ? members.Where(candidate => candidate.NextMark <= at + window).ToList() : [];
            if (included.Count > 0)
            {
                var text = new StringBuilder("[Harness worktree reminder] Isolated subagents with unmerged work. At retirement each ")
                    .Append("branch is parked for the user, not merged into yours:\n");
                foreach (var candidate in included.Take(MaximumReminderLines))
                {
                    var minutes = Math.Max(0, (int)Math.Ceiling((candidate.Activity + retirement - at).TotalMinutes));
                    text.Append(CultureInfo.InvariantCulture, $"- {candidate.Handle} ({candidate.Branch}): {candidate.Work.Describe()}; retires in {minutes} min\n");
                }
                if (included.Count > MaximumReminderLines) text.Append(CultureInfo.InvariantCulture, $"- and {included.Count - MaximumReminderLines} more\n");
                text.Append("For each: merge it (git_inspect diff ref: <handle> to review, then git_sync start source: <handle>), ")
                    .Append("resume it (subagent send), or subagent retire with discard_unmerged: true.");
                // Without an authorizing parent run (none of them ever ran) there is nobody to remind; the marks pass anyway.
                sent |= await NotifyAsync(connection, transaction, owner, family.Key.Parent, included.Select(candidate => candidate.Member).ToArray(),
                    wake: true, text.ToString(), token);
                await using var mark = new NpgsqlCommand("""
                    UPDATE project_branches b SET reminded_at=marked.at FROM team_members m,
                        unnest(@members::uuid[],@marks::timestamptz[]) AS marked(member,at)
                    WHERE m.id=marked.member AND b.conversation_id=m.conversation_id AND b.owner_user_id=m.owner_user_id;
                    """, connection, transaction);
                mark.Parameters.AddWithValue("members", included.Select(candidate => candidate.Member).ToArray());
                mark.Parameters.AddWithValue("marks", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz,
                    included.Select(candidate => candidate.NextMark).ToArray());
                await mark.ExecuteNonQueryAsync(token);
            }
            await ownerDb.CommitAsync(token);
            foreach (var candidate in members)
            {
                var next = included.Contains(candidate) ? NextMark(candidate.Activity, candidate.NextMark, retirement, at) : candidate.NextMark;
                // A held mark is looked at again after a while (a mode switch or a new turn does not signal this worker), not on every pass.
                if (held && next is { } passed && passed <= at) next = at + SubagentStore.DeferredRetirementInterval;
                if (next is { } due && (soonest is null || due < soonest)) soonest = due;
            }
        }
        return (sent, soonest is { } when ? (when > now ? when - now : TimeSpan.Zero) : null);
    }

    // Idle isolated members with unmerged work and a reminder mark left: the owner's, or one parent's (whose team lock the
    // caller holds; their branch rows are then locked NO KEY UPDATE, as checkpoint inserts key-share them).
    private static async Task<(List<(ReminderCandidate Candidate, Guid Team)> Candidates, DateTime Now)> CandidatesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid? parent, TimeSpan retirement,
        CancellationToken token, bool lockRows)
    {
        var candidates = new List<(ReminderCandidate, Guid)>();
        var now = DateTime.UtcNow;
        await using var command = new NpgsqlCommand($"""
            SELECT m.id,m.handle,m.parent_conversation_id,b.branch_name,b.unmerged::text,{SubagentStore.LastActivitySql("m")},b.reminded_at,
                clock_timestamp(),m.team_conversation_id,
                EXISTS (WITH RECURSIVE {CodingStore.ParentChainSql("m.parent_conversation_id")}
                    SELECT 1 FROM parent_chain JOIN coding_conversations plan_mode ON plan_mode.conversation_id=parent_chain.conversation_id
                    WHERE plan_mode.mode='plan')
                OR EXISTS (SELECT 1 FROM execution_scopes quiet WHERE quiet.conversation_id=m.parent_conversation_id AND quiet.kind='ordinary'
                    AND quiet.stopped_at IS NOT NULL)
            FROM team_members m JOIN project_branches b ON b.conversation_id=m.conversation_id AND b.owner_user_id=m.owner_user_id
            WHERE m.owner_user_id=@owner AND (@parent::uuid IS NULL OR m.parent_conversation_id=@parent)
              AND m.isolation='worktree' AND m.retire_requested_at IS NULL AND {SubagentStore.RetirableSql("m")}
              AND NOT {MergingSql("m")} AND b.source_conversation_id IS NOT NULL AND b.status='active' AND b.unmerged IS NOT NULL
            ORDER BY m.parent_conversation_id,m.created_at,m.id
            {(lockRows ? "FOR NO KEY UPDATE OF b" : "")};
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Uuid) { Value = (object?)parent ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            now = reader.GetDateTime(7);
            var activity = reader.GetDateTime(5);
            DateTime? reminded = reader.IsDBNull(6) ? null : reader.GetDateTime(6);
            if (NextMark(activity, reminded, retirement, now) is { } next)
                candidates.Add((new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3),
                    Unmerged.Parse(reader.GetString(4))!, activity, next, reader.GetBoolean(9)), reader.GetGuid(8)));
        }
        return (candidates, now);
    }

    /// <summary>
    /// The reminder mark due for a member last active at <paramref name="activity"/> and last reminded at the mark
    /// <paramref name="reminded"/>: the latest one already passed (a missed mark is not sent late after a newer one), else
    /// the next one; null when every mark was reminded.
    /// </summary>
    internal static DateTime? NextMark(DateTime activity, DateTime? reminded, TimeSpan retirement, DateTime now)
    {
        DateTime? due = null;
        foreach (var fraction in ReminderFractions)
        {
            var mark = activity + retirement * fraction;
            if (reminded is not null && mark <= reminded) continue;
            if (mark > now) return due ?? mark;
            due = mark;
        }
        return due;
    }
}
